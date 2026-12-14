using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.EventBroker.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using System.Linq;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.EventBroker.Controllers;
using Coflnet.Sky.Core;
using Coflnet.Payments.Client.Model;
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using User = Coflnet.Sky.EventBroker.Models.User;
using Newtonsoft.Json;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.EventBroker.Services
{

    public class BaseBackgroundService : BackgroundService
    {
        private IServiceScopeFactory scopeFactory;
        private IConfiguration config;
        private ILogger<BaseBackgroundService> logger;
        private Prometheus.Counter cleanupCount = Prometheus.Metrics.CreateCounter("sky_eventbroker_cleanup", "How many events were cleaned up");
        private Prometheus.Counter paymentConfirmationDroppedCount = Prometheus.Metrics.CreateCounter(
            "sky_eventbroker_payment_confirmation_dropped_total",
            "How many payment events could not be turned into a purchase confirmation and were dropped to keep the partition moving");

        public BaseBackgroundService(
            IServiceScopeFactory scopeFactory, IConfiguration config, ILogger<BaseBackgroundService> logger)
        {
            this.scopeFactory = scopeFactory;
            this.config = config;
            this.logger = logger;
        }
        /// <summary>
        /// Called by asp.net on startup
        /// </summary>
        /// <param name="stoppingToken">is canceled when the applications stops</param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.LogInformation("Migrating database");
            using (var scope = scopeFactory.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<EventDbContext>();
                // make sure all migrations are applied
                await context.Database.MigrateAsync();
            }
            logger.LogInformation("Starting consumer");
            var flipCons = Kafka.KafkaConsumer.Consume(config, config["TOPICS:TRANSACTIONS"], async lp =>
            {
                try
                {

                    using var scope = scopeFactory.CreateScope();
                    var service = GetService(scope);
                    await service.NewTransaction(lp);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error while processing transaction");
                    throw;
                }
            }, stoppingToken, "sky-eventbroker", AutoOffsetReset.Earliest, new TransactionDeserializer());
            var paymentCons = Kafka.KafkaConsumer.Consume(config, config["TOPICS:PAYMENTS"], async payment =>
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    await GetService(scope).NewPayment(payment);
                }
                catch (Exception e)
                {
                    // Deliberately swallowed, unlike the other consumers in this file: the
                    // Payments-side outbox is the durable source of truth for this event, so
                    // nothing is lost by dropping it here, while re-throwing would poison this
                    // partition (no delay, no commit - see Kafka.KafkaConsumer.Consume) and halt
                    // purchase-confirmation delivery for EVERY paying customer because of one
                    // unprocessable message. Losing a single confirmation row is far cheaper than
                    // blocking the whole payments stream.
                    logger.LogCritical(
                        e,
                        "Failed to record purchase confirmation for payment {provider}/{transactionId} (user {userId}); dropping it to keep the partition moving",
                        payment?.PaymentProvider,
                        payment?.PaymentProviderTransactionId,
                        payment?.UserId);
                    paymentConfirmationDroppedCount.Inc();
                }
            }, stoppingToken, "sky-eventbroker-payment-confirmations", AutoOffsetReset.Earliest, new PaymentDeserializer());
            var verifyBackoff = new ConsumeBackoff();
            var verfify = KeepConsuming("verification", verifyBackoff, () => Kafka.KafkaConsumer.ConsumeBatch<VerificationEvent>(config, config["TOPICS:VERIFIED"], async batch =>
            {
                try
                {
                    foreach (var lp in batch)
                    {
                        logger.LogInformation("Verification event received for {user}", lp.UserId);
                        using var scope = scopeFactory.CreateScope();
                        var service = GetService(scope);
                        await service.Verified(lp.UserId, lp.MinecraftUuid, lp.ExistingConCount);
                    }
                    verifyBackoff.Reset();
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error while processing verification");
                    throw;
                }
            }, stoppingToken, "sky-eventbroker", 2), stoppingToken);
            var notificationBackoff = new ConsumeBackoff();
            var notification = KeepConsuming("notification", notificationBackoff, () => Kafka.KafkaConsumer.ConsumeBatch(config, config["TOPICS:NOTIFICATIONS"], async lp =>
            {
                try
                {
                    await Parallel.ForEachAsync(lp, async (item, c) =>
                    {
                        await ProcessNotification(item);
                    });
                    notificationBackoff.Reset();
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error while processing notification");
                }
            }, stoppingToken, "sky-eventbroker", 3, AutoOffsetReset.Latest, new NotificationDeserializer()), stoppingToken);

            var lowballTopic = config["TOPICS:LOWBALL_OFFERS"];
            Task lowball = Task.CompletedTask;
            if (!string.IsNullOrEmpty(lowballTopic))
            {
                var lowballBackoff = new ConsumeBackoff();
                lowball = KeepConsuming("lowball", lowballBackoff, () => Kafka.KafkaConsumer.ConsumeBatch<LowballOfferMessage>(config, lowballTopic, async batch =>
                {
                    try
                    {
                        foreach (var offer in batch)
                        {
                            await ProcessLowballOffer(offer);
                        }
                        lowballBackoff.Reset();
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Error while processing lowball offer");
                    }
                }, stoppingToken, "sky-eventbroker-lowball", 5, AutoOffsetReset.Latest), stoppingToken);
            }

            var cleanUp = Task.Run(async () =>
            {
                logger.LogInformation("Starting cleanup task");
                while (!stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMinutes(1));
                    try
                    {
                        using var scope = scopeFactory.CreateScope();
                        var service = GetService(scope);
                        var count = await service.CleanDb();
                        cleanupCount.Inc(count);
                    }
                    catch (Exception e)
                    {
                        logger.LogError(e, "Error while cleaning db");
                    }
                }
                logger.LogInformation("Stopping cleanup task");
            });
            var purchaseConfirmationDelivery =
                DeliverPurchaseConfirmations(stoppingToken);

            stoppingToken.Register(() =>
            {
                // force sending notifications
                Console.WriteLine("quiting");
            });

            var completed = await Task.WhenAny(
                flipCons,
                paymentCons,
                verfify,
                cleanUp,
                notification,
                lowball,
                RefreshConfirmationMetrics(stoppingToken),
                purchaseConfirmationDelivery);
            logger.LogError("A background task exited");
            await completed;
            throw new Exception("A background task exited without an error");
        }

        private Task KeepConsuming(string name, ConsumeBackoff backoff, Func<Task> consumeOnce, CancellationToken stoppingToken)
        {
            return ConsumeRetryLoop.RunAsync(name, consumeOnce, backoff, logger, stoppingToken);
        }

        // Refresh on startup and independently of potentially slow SMTP attempts.
        private async Task RefreshConfirmationMetrics(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<PurchaseConfirmationDeliveryService>();
                    await service.RefreshMetricsAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Could not refresh purchase confirmation metrics");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }

        private async Task DeliverPurchaseConfirmations(
            CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var service = scope.ServiceProvider
                        .GetRequiredService<PurchaseConfirmationDeliveryService>();
                    if (!await service.ProcessOneAsync(stoppingToken))
                        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "Purchase confirmation delivery iteration failed");
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    }
                    catch (OperationCanceledException)
                        when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }

        private async Task ProcessNotification(FirebaseNotification notification)
        {
            if (!(notification.data?.TryGetValue("userId", out var userId) ?? false))
            {
                logger.LogError("Notification event received without userId");
                return;
            }
            using var scope = scopeFactory.CreateScope();
            var service = GetService(scope);
            await service.AddMessage(new MessageContainer()
            {
                Message = notification.body,
                SourceSubId = SourceSubId(notification.data, userId),
                ImageLink = notification.icon,
                Data = notification.data,
                SourceType = SourceType.Subscription.ToString(),
                Link = notification.click_action,
                Summary = notification.title,
                Reference = NotificationReference(notification),
                User = new User()
                {
                    UserId = userId
                }
            });
            logger.LogInformation("Notification event received for {user}", userId);
        }

        /// <summary>
        /// The subId with its whitelist tags; empty when the notification has no subId
        /// </summary>
        private string SourceSubId(Dictionary<string, string> data, string userId)
        {
            if (data.TryGetValue("subId", out var subId))
                return subId + WhitelistSuffix(data);
            logger.LogWarning("Notification event for {user} has no subId, delivering it with an empty one", userId);
            return "";
        }

        /// <summary>
        /// Appends the whitelist tags (";a,b") to the subId; a null, empty or unparsable whitelist adds nothing
        /// </summary>
        private string WhitelistSuffix(Dictionary<string, string> data)
        {
            if (!data.TryGetValue("whitelist", out var whitelistData) || string.IsNullOrWhiteSpace(whitelistData))
                return "";
            ListEntry whitelist;
            try
            {
                whitelist = JsonConvert.DeserializeObject<ListEntry>(whitelistData);
            }
            catch (JsonException e)
            {
                logger.LogWarning(e, "Could not parse whitelist of notification, ignoring it");
                return "";
            }
            if (whitelist?.Tags == null || whitelist.Tags.Count == 0)
                return "";
            return ";" + string.Join(',', whitelist.Tags);
        }

        /// <summary>
        /// Builds the de-duplication reference (max 32 chars) of a subscription notification.
        /// Flip titles ("New whitelisted auction for ...") alone exceed 32 chars, so truncating title + auction id
        /// cut the auction id off and every later flip of the same item was dropped as already sent.
        /// Hashing keeps title and link both significant.
        /// </summary>
        private static string NotificationReference(FirebaseNotification notification)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(notification.title + "|" + notification.click_action));
            return Convert.ToHexString(hash)[..32];
        }

        private async Task ProcessLowballOffer(LowballOfferMessage offer)
        {
            using var scope = scopeFactory.CreateScope();
            var service = GetService(scope);
            var db = scope.ServiceProvider.GetRequiredService<EventDbContext>();
            var sourceType = SourceType.Lowball.ToString();

            var subs = await db.Subscriptions
                .Where(s => s.SourceType == sourceType || s.SourceType == "*" || s.SourceType == "Any")
                .Include(s => s.Targets).ThenInclude(t => t.Target)
                .ToListAsync();

            var itemLink = $"https://sky.coflnet.com/item/{offer.ItemTag}";
            var cleanName = offer.ItemName?.Replace("§", "").TrimStart() ?? offer.ItemTag;
            var priceText = offer.AskingPrice.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

            var notifiedUsers = new HashSet<string>();
            foreach (var sub in subs)
            {
                if (notifiedUsers.Contains(sub.UserId))
                    continue;
                notifiedUsers.Add(sub.UserId);

                await service.AddMessage(new MessageContainer()
                {
                    Message = $"New lowball offer: {cleanName} for {priceText} coins",
                    Summary = $"Lowball: {cleanName}",
                    SourceType = sourceType,
                    SourceSubId = offer.ItemTag,
                    Link = itemLink,
                    ImageLink = $"https://sky.coflnet.com/static/icon/{offer.ItemTag}",
                    Reference = ("lb" + offer.OfferId.ToString()[..8]).Truncate(32),
                    User = new User() { UserId = sub.UserId }
                });
            }

            logger.LogInformation("Lowball offer {OfferId} for {ItemTag} notified {Count} users", offer.OfferId, offer.ItemTag, notifiedUsers.Count);
        }

        [DataContract]
        public class VerificationEvent
        {
            /// <summary>
            /// UserId of the user
            /// </summary>
            /// <value></value>
            [DataMember(Name = "userId")]
            public string UserId { get; set; }
            /// <summary>
            /// Minecraft uuid of the verified account
            /// </summary>
            /// <value></value>
            [DataMember(Name = "uuid")]
            public string MinecraftUuid { get; set; }
            /// <summary>
            /// How many existing verifications are on this minecraft account
            /// </summary>
            [DataMember(Name = "existing")]
            public int ExistingConCount { get; set; }
        }


        public class TransactionDeserializer : IDeserializer<TransactionEvent>
        {
            public TransactionEvent Deserialize(ReadOnlySpan<byte> data, bool isNull, SerializationContext context)
            {
                return Newtonsoft.Json.JsonConvert.DeserializeObject<TransactionEvent>(System.Text.Encoding.UTF8.GetString(data));
            }
        }
        public class PaymentDeserializer : IDeserializer<PaymentEvent>
        {
            public PaymentEvent Deserialize(ReadOnlySpan<byte> data, bool isNull, SerializationContext context)
            {
                return Newtonsoft.Json.JsonConvert.DeserializeObject<PaymentEvent>(System.Text.Encoding.UTF8.GetString(data));
            }
        }
        public class NotificationDeserializer : IDeserializer<FirebaseNotification>
        {
            public FirebaseNotification Deserialize(ReadOnlySpan<byte> data, bool isNull, SerializationContext context)
            {
                return Newtonsoft.Json.JsonConvert.DeserializeObject<FirebaseNotification>(System.Text.Encoding.UTF8.GetString(data));
            }
        }

        private MessageService GetService(IServiceScope scope)
        {
            return scope.ServiceProvider.GetRequiredService<MessageService>();
        }
    }

    [DataContract]
    public class LowballOfferMessage
    {
        [DataMember(Name = "offerId")]
        public Guid OfferId { get; set; }
        [DataMember(Name = "userId")]
        public string UserId { get; set; }
        [DataMember(Name = "itemTag")]
        public string ItemTag { get; set; }
        [DataMember(Name = "itemName")]
        public string ItemName { get; set; }
        [DataMember(Name = "askingPrice")]
        public long AskingPrice { get; set; }
        [DataMember(Name = "minecraftAccount")]
        public Guid MinecraftAccount { get; set; }
        [DataMember(Name = "createdAt")]
        public DateTimeOffset CreatedAt { get; set; }
        [DataMember(Name = "apiAuctionJson")]
        public string ApiAuctionJson { get; set; }
        [DataMember(Name = "itemCount")]
        public int ItemCount { get; set; }
    }
}
