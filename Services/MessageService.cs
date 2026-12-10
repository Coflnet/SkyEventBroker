using System.Threading.Tasks;
using Coflnet.Sky.EventBroker.Models;
using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using Newtonsoft.Json;
using Coflnet.Payments.Client.Model;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.Commands.Shared;
using Microsoft.Extensions.Configuration;
using System.Text;
using RestSharp;
using System.Text.RegularExpressions;
using System.Net.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Coflnet.Sky.EventBroker.Services
{
    public class MessageService
    {
        internal const int CleanupBatchSize = 500;
        internal const string DiscordWebhookClient = "DiscordWebhook";
        private static readonly Prometheus.Counter purchaseConfirmationNoEmailCount = Prometheus.Metrics.CreateCounter(
            "sky_eventbroker_purchase_confirmation_no_email",
            "How many purchase confirmations were dropped because no email address could be found for the paying user");
        private static readonly Prometheus.Counter renewalReminderNoEmailCount = Prometheus.Metrics.CreateCounter(
            "sky_eventbroker_renewal_reminder_no_email_total",
            "How many renewal reminders found no email address for the user at queue time (resolved again when sending)");
        private EventDbContext db;
        private ConnectionMultiplexer connection;
        private Payments.Client.Api.ProductsApi productsApi;
        private ILogger<MessageService> Logger;
        private AsyncUserLockService lockService;
        private SettingsService settingsService;
        private IConfiguration config;
        private PremiumService premiumService;
        private DoubleNotificationPreventer doubleNotificationPreventer;
        private FirebasePushService pushService;
        private Coflnet.Sky.Indexer.Client.Api.IUserApi userApi;
        private readonly IHttpClientFactory httpClients;

        public MessageService(EventDbContext db, ConnectionMultiplexer connection, Payments.Client.Api.ProductsApi productsApi,
                        ILogger<MessageService> logger, AsyncUserLockService lockService, SettingsService settingsService, IConfiguration config, PremiumService premiumService,
                        DoubleNotificationPreventer doubleNotificationPreventer, FirebasePushService pushService,
                        Coflnet.Sky.Indexer.Client.Api.IUserApi userApi, IHttpClientFactory httpClients)
        {
            this.pushService = pushService;
            this.db = db;
            this.connection = connection;
            this.productsApi = productsApi;
            Logger = logger;
            this.lockService = lockService;
            this.settingsService = settingsService;
            this.config = config;
            this.premiumService = premiumService;
            this.doubleNotificationPreventer = doubleNotificationPreventer;
            this.userApi = userApi;
            this.httpClients = httpClients;
        }

        // Durable consumers deduplicate at enqueue time and must be able to retry failed delivery.
        public async Task<MessageContainer> AddMessage(MessageContainer message, bool retryFailures = false)
        {
            message.Data = NormalizeData(message.Data);
            if (message.Timestamp == default || message.Timestamp < DateTime.Now - TimeSpan.FromDays(1))
            {
                message.Timestamp = DateTime.Now;
            }
            if (string.IsNullOrEmpty(message.Reference))
                message.Reference = message.Message.GetHashCode().ToString();
            if (!retryFailures && !doubleNotificationPreventer.HasNeverBeenSeen(message.User.UserId, message.Reference))
            {
                Logger.LogInformation("Message already sent for {userId} (reference {reference})", message.User.UserId, message.Reference);
                return message;
            }
            var subs = await db.Subscriptions.Where(s => (s.SourceType == message.SourceType || s.SourceType == "*" || s.SourceType == "Any") && s.UserId == message.User.UserId).Include(s => s.Targets).ThenInclude(t => t.Target).ToListAsync();

            var receivedCount = 1L;
            if (!IsInGameDeactivated(subs, message))
            {
                receivedCount = await SendInGame(message);
            }
            Logger.LogInformation("published for {user} source {source} count {count}, subscriptions {subcount}; reference {Reference}", message.User.UserId, message.SourceType, receivedCount, subs.Count, message.Reference);
            foreach (var sub in subs)
            {
                if (!IsAllowed(message, sub))
                {
                    Logger.LogInformation("not allowed for {user} source {source} sub {sub}; reference {Reference}", message.User.UserId, message.SourceType, sub.Id, message.Reference);
                    continue;
                }
                foreach (var target in sub.Targets)
                {
                    if (target.Target == null || target.Target.UserId != sub.UserId)
                        continue;
                    if (target.IsDisabled)
                    {
                        Logger.LogInformation("target {targetId} ({targetType}) is disabled, skipping; reference {Reference}", target.Target.Id, target.Target.Type, message.Reference);
                        continue;
                    }
                    if (target.Target.When == NotificationTarget.NotifyWhen.NEVER)
                    {
                        // "never notify" targets (e.g. the in-game disable marker) only signal intent, they are never sent to
                        Logger.LogInformation("target {targetId} ({targetType}) is set to never notify, skipping; reference {Reference}", target.Target.Id, target.Target.Type, message.Reference);
                        continue;
                    }
                    try
                    {
                        var result = await SendToTarget(message, target.Target);
                        if (result == PushResult.InvalidToken)
                        {
                            target.IsDisabled = true;
                            db.Update(target);
                            await db.SaveChangesAsync();
                            Logger.LogInformation("disabled target {targetId} ({targetType}) for user {userId} as it was rejected; reference {Reference}", target.Target.Id, target.Target.Type, message.User.UserId, message.Reference);
                        }
                        else if (result == PushResult.Sent)
                            Logger.LogInformation("sent message to target {targetId} ({targetType}) from user {userId}; reference {Reference}", target.Target.Id, target.Target.Type, message.User.UserId, message.Reference);
                        else
                        {
                            // Temporary failures must not disable the target.
                            Logger.LogWarning("could not send message to target {targetId} ({targetType}) from user {userId} ({result}); reference {Reference}", target.Target.Id, target.Target.Type, message.User.UserId, result, message.Reference);
                            if (retryFailures)
                                throw new InvalidOperationException("Notification target temporarily unavailable");
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.LogError("Error {errorType} while sending message to target {targetId} ({targetType}) from user {userId}; reference {Reference}", e.GetType().Name, target.Target.Id, target.Target.Type, message.User.UserId, message.Reference);
                        if (retryFailures)
                            throw;
                    }
                }
            }
            // message has been received by someone and can be dropped
            if (receivedCount > 0 || (!message.Setings?.StoreIfOffline ?? true) || message.Id != 0)
                return message;

            // not sure if someone received the message, store it
            try
            {
                db.Messages.Add(message);
                await db.SaveChangesAsync();
                Logger.LogDebug("Stored offline message {Reference} for {UserId}", message.Reference, message.User.UserId);
            }
            catch (Exception e)
            {
                Logger.LogError("Error {errorType} while saving message for user {userId} (reference {reference})", e.GetType().Name, message.User.UserId, message.Reference);
                if (retryFailures)
                    throw;
            }

            return message;
        }

        /// <summary>
        /// The controllers read bodies with System.Text.Json, so an object <see cref="MessageContainer.Data"/> arrives as a
        /// JsonElement, which Newtonsoft (used to publish to the mod) would write as {"ValueKind":..} and lose the content.
        /// </summary>
        internal static object NormalizeData(object data)
        {
            if (data is not System.Text.Json.JsonElement element)
                return data;
            if (element.ValueKind is System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null)
                return null;
            return Newtonsoft.Json.Linq.JToken.Parse(element.GetRawText());
        }

        private async Task<long> SendInGame(MessageContainer message)
        {
            var pubsub = connection.GetSubscriber();
            var serialized = JsonConvert.SerializeObject(message);
            return await pubsub.PublishAsync(RedisChannel.Literal("uev" + message.User.UserId), serialized);
        }

        private static bool IsAllowed(MessageContainer message, Subscription sub)
        {
            if (sub.SourceSubIdRegex == null || sub.SourceSubIdRegex == "All" || sub.SourceSubIdRegex == "*")
                return true;
            // only .* is allowed as wildcard, to avoid getting DOSed with regex
            var converted = "^" + Regex.Escape(sub.SourceSubIdRegex).Replace(".\\*", ".*") + "$";
            return Regex.IsMatch(message.SourceSubId, converted, RegexOptions.NonBacktracking);
        }

        private static bool IsInGameDeactivated(List<Subscription> subs, MessageContainer message)
        {
            // Only subscriptions that actually match this message may suppress the default in-game send,
            // so disabling in-game on one notifier does not silence others (or messages from other sources).
            // Any explicit in-game target on a matching subscription takes over the default delivery:
            // InGame/ALWAYS is then sent by the target loop, InGame/NEVER (the disable marker) suppresses it.
            // Note: this reads the target, not the connection's IsDisabled flag, so the marker still works
            // even though the frontend attaches it with a disabled connection.
            return subs.Where(s => IsAllowed(message, s))
                .Any(s => s.Targets.Any(t => t.Target?.Type == NotificationTarget.TargetType.InGame && t.Target.UserId == s.UserId));
        }

        /// <summary>
        /// Sends the message to the target
        /// </summary>
        /// <param name="message"></param>
        /// <param name="target"></param>
        /// <returns>How the delivery attempt went</returns>
        public async Task<PushResult> SendToTarget(MessageContainer message, NotificationTarget target)
        {
            if (target.Type == NotificationTarget.TargetType.DiscordWebhook)
            {
                return await SendWebhook(message, target);
            }
            if (target.Type == NotificationTarget.TargetType.FIREBASE)
            {
                return await SendFirebase(message, target);
            }
            if (target.Type == NotificationTarget.TargetType.InGame)
            {
                Logger.LogInformation("Sending in-game message to {userId}", message.User.UserId);
                await SendInGame(message);
                return PushResult.Sent; // make it allways "successful" so that the target is not disabled
            }
            return PushResult.TemporaryFailure;
        }


        /// <summary>
        /// Attempts to send a push notification via firebase cloud messaging
        /// </summary>
        /// <param name="message"></param>
        /// <param name="target"></param>
        /// <returns>the outcome of the delivery attempt</returns>
        public async Task<PushResult> SendFirebase(MessageContainer message, NotificationTarget target)
        {
            var data = message.Data as Dictionary<string, string>;
            var notification = new FirebaseNotification(message.Summary, message.Message, message.Link, message.ImageLink, null, data);
            var result = await pushService.SendAsync(target.Target, notification);
            if (result == PushResult.NotConfigured)
                return result;
            target.UseCount++;
            db.Update(target);
            await db.SaveChangesAsync();
            return result;
        }

        internal static bool TryGetDiscordWebhookUri(string target, out Uri uri)
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out uri) || !uri.IsWellFormedOriginalString()
                || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || uri.Fragment.Length != 0 || uri.Host is not ("discord.com" or "discordapp.com")
                || !Regex.IsMatch(uri.AbsolutePath, @"\A/api/(?:v[0-9]+/)?webhooks/[0-9]+/[A-Za-z0-9_-]+\z", RegexOptions.NonBacktracking))
                return false;

            // Legacy webhook URLs use the same path and token on Discord's current host.
            if (uri.Host == "discordapp.com")
                uri = new UriBuilder(uri) { Host = "discord.com" }.Uri;
            return true;
        }

        private async Task<PushResult> SendWebhook(MessageContainer message, NotificationTarget target)
        {
            if (!TryGetDiscordWebhookUri(target.Target, out var webhook))
                return PushResult.InvalidToken;
            var url = QueryHelpers.ParseQuery(webhook.Query).ContainsKey("wait")
                ? webhook.AbsoluteUri : QueryHelpers.AddQueryString(webhook.AbsoluteUri, "wait", "true");
            using var client = httpClients.CreateClient(DiscordWebhookClient);
            if (!(Uri.TryCreate(message.Link, UriKind.Absolute, out var uriResult) && uriResult.Scheme == Uri.UriSchemeHttp))
                Logger.LogWarning("Notification contained an invalid link; using the default");
            message.Link ??= "https://sky.coflnet.com";
            var replacedMinecraftFormat = Regex.Replace(message.Message, "§[0-9a-fklmnor]", "");
            var body = JsonConvert.SerializeObject(new
            {
                embeds = new[] { new {
                    description = replacedMinecraftFormat,
                    url = message.Link,
                    title = message.Summary,
                    footer = new { text = "SkyCofl", icon_url = "https://sky.coflnet.com/logo192.png" },
                    thumbnail = new { url = message.ImageLink },
                    avatar_url = "https://sky.coflnet.com/logo192.png",
                    } }
            });
            using var response = await client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));
            Logger.LogInformation("sent to webhook target {targetId} with status {status}; reference {Reference}", target.Id, response.StatusCode, message.Reference);
            if (response.IsSuccessStatusCode)
                return PushResult.Sent;
            return response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
                ? PushResult.InvalidToken : PushResult.TemporaryFailure;
        }

        internal Task Received(string refence)
        {
            var confirm = new ReceiveConfirm() { Reference = refence, Timestamp = DateTime.UtcNow };
            db.Confirms.Add(confirm);
            return db.SaveChangesAsync();
        }

        internal async Task NewTransaction(TransactionEvent lp)
        {
            if (lp.UserId == null)
                return;
            var message = $"Your topup of {FormatCoins(lp.Amount)} CoflCoins was received";
            if (lp.Amount < 1800)
                message = $"You received {FormatCoins(lp.Amount)} CoflCoins";
            if (lp.ProductSlug == "compensation")
                if (lp.Amount < 0)
                    message = $"{FormatCoins(lp.Amount)} CoflCoins were deducted from your account for {lp.Reference}";
                else
                    message = $"You received {FormatCoins(lp.Amount)} CoflCoins as compensation for {lp.Reference}";
            if (lp.ProductSlug == config["PRODUCTS:VERIFY_MC"])
                return;
            if (lp.ProductSlug == config["PRODUCTS:REFERRAL_BONUS"])
                message = $"You received {FormatCoins(lp.Amount)} CoflCoins from the referral system";
            var sourceType = "topup";
            if (lp.ProductSlug == config["PRODUCTS:TEST_PREMIUM"])
            {
                var product = await productsApi.ProductsPProductSlugGetAsync(lp.ProductSlug);
                var timeInDays = TimeSpan.FromSeconds(product.OwnershipSeconds).TotalDays;
                message = $"You received {timeInDays} days of test premium for verifying your minecraft account";
            }
            else if (lp.ProductSlug == "transfer")
            {
                if (lp.Amount > 0)
                    message = $"You received {FormatCoins(lp.Amount)} CoflCoins from someone";
                else
                    message = $"You sent {FormatCoins(lp.Amount)} CoflCoins";
            }
            else if (lp.Amount < 0)
            {
                var product = await productsApi.ProductsPProductSlugGetAsync(lp.ProductSlug);
                message = $"You purchased {product?.Title ?? lp.ProductSlug}";
            }
            if (lp.Amount < 0)
                sourceType = "purchase";

            if (lp.Timestamp > DateTime.UtcNow - TimeSpan.FromHours(1))
                await AddMessage(new MessageContainer()
                {
                    Data = lp,
                    Message = message,
                    Reference = "transaction" + lp.Id,
                    SourceType = sourceType,
                    Setings = new Models.Settings() { ConfirmDelivery = true, PlaySound = true },
                    User = new Models.User()
                    {
                        UserId = lp.UserId
                    }
                });

            await lockService.GetLock(lp.UserId, async (u) =>
            {
                Logger.LogInformation("handling transaction for {user}", lp.UserId);
                var current = await settingsService.GetCurrentValue<AccountInfo>(u, "accountInfo", default);

                if (current == null)
                {
                    Logger.LogInformation($"No account info found for {u}");
                    return;
                }
                if (lp.ProductSlug.Contains("premium"))
                {
                    var tierExpiry = await premiumService.GetCurrentTier(lp.UserId);
                    if (tierExpiry.Item2 > DateTime.Now)
                    {
                        current.ExpiresAt = tierExpiry.Item2;
                        current.Tier = Enum.Parse<AccountTier>(tierExpiry.Item1.ToString());
                        Logger.LogInformation("new premium time {time} for {user} ({tier})", tierExpiry.Item2, lp.UserId, tierExpiry.Item1);
                        await settingsService.UpdateSetting(u, "accountInfo", current);
                    }
                }
            });
        }

        internal async Task NewPayment(PaymentEvent payment)
        {
            if (payment == null
                || string.IsNullOrWhiteSpace(payment.PaymentProviderTransactionId)
                || string.IsNullOrWhiteSpace(payment.UserId))
                return;

            var isReminder = PurchaseConfirmationEmailService.IsRenewalReminder(payment);
            var confirmationReference = PurchaseConfirmationReference(
                payment.PaymentProvider,
                payment.PaymentProviderTransactionId,
                payment.ConfirmationType);
            if (await db.PurchaseConfirmationDeliveries.AnyAsync(
                    delivery => delivery.Reference == confirmationReference))
            {
                Logger.LogInformation(
                    "{Kind} {Reference} skipped as duplicate (provider {Provider}, transaction {TransactionId})",
                    Kind(isReminder), confirmationReference, payment.PaymentProvider, payment.PaymentProviderTransactionId);
                return;
            }
            // the event already carries the email on the stripe/paypal paths; only hit the
            // indexer when it doesn't, to avoid a needless round-trip
            var email = payment.Email;
            if (string.IsNullOrWhiteSpace(email))
                email = await TryGetIndexerEmail(
                    payment.UserId, confirmationReference, payment.PaymentProvider, isReminder);
            // Delivery of the purchased good must never depend on resolving an email here.
            // Whether the lookup above failed, threw, or simply returned nothing, the row below
            // is always enqueued (Recipient may be null). PurchaseConfirmationDeliveryService
            // re-resolves the recipient at send time and retries through its own
            // backoff/park-after-MaxAttempts machinery, so a missing address only delays the
            // receipt email - it can no longer drop the confirmation entirely.
            var accountInfo = await settingsService.GetCurrentValue<AccountInfo>(
                payment.UserId,
                "accountInfo",
                () => null);
            var now = DateTime.UtcNow;
            db.PurchaseConfirmationDeliveries.Add(
                new PurchaseConfirmationDelivery
                {
                    Reference = confirmationReference,
                    Recipient = email,
                    Locale = payment.LegalLocale ?? accountInfo?.Locale,
                    Payload = JsonConvert.SerializeObject(payment),
                    CreatedAt = now,
                    NextAttemptAt = now
                });
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                if (!await db.PurchaseConfirmationDeliveries.AnyAsync(
                        delivery => delivery.Reference == confirmationReference))
                    throw;
                Logger.LogInformation(
                    "Purchase confirmation {Reference} skipped as duplicate after concurrent insert (provider {Provider}, transaction {TransactionId})",
                    Kind(isReminder), confirmationReference, payment.PaymentProvider, payment.PaymentProviderTransactionId);
                return;
            }
            Logger.LogInformation(
                "{Kind} {Reference} queued (provider {Provider}, transaction {TransactionId}, recipient found {HasRecipient})",
                Kind(isReminder),
                confirmationReference, payment.PaymentProvider, payment.PaymentProviderTransactionId,
                !string.IsNullOrWhiteSpace(email));
        }

        /// <summary>
        /// Resolves the account email via the indexer for the payment paths that don't already
        /// carry one on the event. Never throws: an unknown user surfaces from the indexer as
        /// <see cref="Coflnet.Sky.Indexer.Client.Client.ApiException"/> ("user_not_found"), and
        /// that exception used to propagate out of <see cref="NewPayment"/>, into the un-caught
        /// payments Kafka consumer, and poison the whole partition (see
        /// <see cref="BaseBackgroundService"/>). A missing or erroring email is a data condition,
        /// not something retrying the same message would fix, so this logs and returns null
        /// instead - the caller always enqueues the confirmation regardless.
        /// </summary>
        private async Task<string> TryGetIndexerEmail(
            string userId,
            string confirmationReference,
            string provider,
            bool isReminder)
        {
            try
            {
                var user = await userApi.UserEmailGetAsync(userId);
                return user?.Email;
            }
            catch (Coflnet.Sky.Indexer.Client.Client.ApiException exception)
            {
                (isReminder ? renewalReminderNoEmailCount : purchaseConfirmationNoEmailCount).Inc();
                Logger.LogWarning(
                    exception,
                    "Indexer lookup failed for {kind} {reference} (provider {provider}); it will still be enqueued and the recipient resolved later",
                    Kind(isReminder),
                    confirmationReference,
                    provider);
                return null;
            }
            catch (Exception exception)
            {
                (isReminder ? renewalReminderNoEmailCount : purchaseConfirmationNoEmailCount).Inc();
                Logger.LogWarning(
                    exception,
                    "Unexpected error resolving account email for {kind} {reference} (provider {provider}); it will still be enqueued and the recipient resolved later",
                    Kind(isReminder),
                    confirmationReference,
                    provider);
                return null;
            }
        }

        private static string Kind(bool isReminder) => isReminder ? "Renewal reminder" : "Purchase confirmation";

        internal static string PurchaseConfirmationReference(
            string provider,
            string paymentId,
            string confirmationType = null)
        {
            provider = provider?.Trim().ToLowerInvariant();
            paymentId = paymentId?.Trim();
            confirmationType = confirmationType?.Trim().ToLowerInvariant();
            var hash = System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    confirmationType == null
                        ? $"{provider}\0{paymentId}"
                        : $"{provider}\0{paymentId}\0{confirmationType}"));
            return "mail" + Convert.ToHexString(hash)[..24];
        }

        private static string FormatCoins(double amount)
        {
            return string.Format("{0:n0}", Convert.ToInt32(amount));
        }

        internal async Task<IEnumerable<MessageContainer>> GetMessages(string userId)
        {
            return await db.Messages.Where(m => m.User.UserId == userId).Include(m => m.Setings).ToListAsync();
        }

        internal async Task<int> CleanDb()
        {
            var minTime = DateTime.UtcNow - TimeSpan.FromMinutes(1);
            var oldestTime = DateTime.UtcNow - TimeSpan.FromDays(30);
            var candidates = await db.Messages
                .Where(m => m.Timestamp < oldestTime
                    && !db.ScheduledMessages.Any(s => s.Message == m))
                .OrderBy(m => m.Timestamp)
                .Select(m => new
                {
                    m.Id,
                    SettingsId = EF.Property<int?>(m, "SetingsId"),
                    UserId = EF.Property<int?>(m, "UserId")
                })
                .Take(CleanupBatchSize)
                .ToListAsync();
            if (candidates.Count < CleanupBatchSize)
            {
                candidates.AddRange(await db.Messages
                    .Where(m => m.Timestamp >= oldestTime
                        && m.Timestamp < minTime
                        && !m.Setings.StoreIfOffline
                        && !db.ScheduledMessages.Any(s => s.Message == m))
                    .OrderBy(m => m.Timestamp)
                    .Select(m => new
                    {
                        m.Id,
                        SettingsId = EF.Property<int?>(m, "SetingsId"),
                        UserId = EF.Property<int?>(m, "UserId")
                    })
                    .Take(CleanupBatchSize - candidates.Count)
                    .ToListAsync());
            }

            if (candidates.Count == 0)
                return 0;

            var messageIds = candidates.Select(c => c.Id).ToArray();
            var settingsIds = candidates.Where(c => c.SettingsId.HasValue)
                .Select(c => c.SettingsId.Value).Distinct().ToArray();
            var userIds = candidates.Where(c => c.UserId.HasValue)
                .Select(c => c.UserId.Value).Distinct().ToArray();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var removed = await db.Messages
                .Where(m => messageIds.Contains(m.Id)
                    && (m.Timestamp < oldestTime
                        || m.Timestamp < minTime && !m.Setings.StoreIfOffline)
                    && !db.ScheduledMessages.Any(s => s.Message == m))
                .ExecuteDeleteAsync();
            await db.Set<Models.Settings>()
                .Where(s => settingsIds.Contains(s.Id)
                    && !db.Messages.Any(m => EF.Property<int?>(m, "SetingsId") == s.Id))
                .ExecuteDeleteAsync();
            await db.Set<Models.User>()
                .Where(u => userIds.Contains(u.Id)
                    && !db.Messages.Any(m => EF.Property<int?>(m, "UserId") == u.Id))
                .ExecuteDeleteAsync();
            await transaction.CommitAsync();
            Logger.LogInformation("Removed {remCount} messages from db", removed);
            return removed;
        }

        internal async Task Verified(string userId, string minecraftUuid, int verifiedCount)
        {
            await AddMessage(new MessageContainer()
            {
                Data = minecraftUuid,
                Message = "You successfully verified your minecraft account",
                Reference = minecraftUuid,
                SourceType = "mcVerify",
                Setings = new Models.Settings() { ConfirmDelivery = true, PlaySound = true },
                User = new Models.User()
                {
                    UserId = userId
                }
            });

            if (verifiedCount != 0)
            {
                if (verifiedCount > 0) // don't send anything for autoconnected accounts
                    await VerifiedAlready(userId, minecraftUuid);
                return;
            }

            await lockService.GetLock(userId, async (u) =>
            {
                var current = await settingsService.GetCurrentValue<AccountInfo>(u, "accountInfo", () => null);
                if (current == null)
                {
                    Logger.LogInformation("No account info found for {userId}", userId);
                    return;
                }
                current.McIds.Add(minecraftUuid);
                await settingsService.UpdateSetting(u, "accountInfo", current);
            });
        }

        internal async Task VerifiedAlready(string userId, string minecraftUuid)
        {
            await AddMessage(new MessageContainer()
            {
                Data = minecraftUuid,
                Message = "Since the verification bonus was already claimed for your minecraft account it won't be awarded again.",
                Reference = minecraftUuid,
                SourceType = "mcVerify",
                Setings = new Models.Settings() { ConfirmDelivery = true, PlaySound = true },
                User = new Models.User()
                {
                    UserId = userId
                }
            });
        }
    }
}
