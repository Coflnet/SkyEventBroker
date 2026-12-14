using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.EventBroker.Models;
using Coflnet.Sky.EventBroker.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.EventBroker.Controllers;

public class PurchaseConfirmationControllerTests
{
    [Test]
    public async Task SentConfirmationIsReportedOnlyWithInternalToken()
    {
        await using var db = await CreateDb();
        var reference = MessageService.PurchaseConfirmationReference("coflcoins", "42", "service_purchase");
        db.PurchaseConfirmationDeliveries.Add(Row(reference, sentAt: DateTime.UtcNow));
        await db.SaveChangesAsync();

        Assert.That(await CreateController(db, suppliedToken: null).Get("coflcoins", "42", "service_purchase"),
            Is.TypeOf<UnauthorizedResult>());
        Assert.That(await CreateController(db).Get("coflcoins", "42", "service_purchase"),
            Is.TypeOf<NoContentResult>());
    }

    [Test]
    public async Task SubscriptionConfirmationWithoutTypeIsFoundByNullTypeReference()
    {
        await using var db = await CreateDb();
        var reference = MessageService.PurchaseConfirmationReference("paypal", "I-1");
        db.PurchaseConfirmationDeliveries.Add(Row(reference, sentAt: DateTime.UtcNow));
        await db.SaveChangesAsync();

        Assert.That(await CreateController(db).Get("paypal", "I-1"), Is.TypeOf<NoContentResult>());
    }

    [Test]
    public void ConfirmationTypeRouteSegmentIsOptional()
    {
        var template = typeof(PurchaseConfirmationController)
            .GetMethod(nameof(PurchaseConfirmationController.Get))
            .GetCustomAttributes(typeof(HttpGetAttribute), false)
            .Cast<HttpGetAttribute>()
            .Single()
            .Template;

        Assert.That(template, Does.EndWith("{confirmationType?}"));
    }

    private const string Token = "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";
    private const string OperatorToken = "yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy";

    private static async Task<EventDbContext> CreateDb()
    {
        var db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>()
            .UseSqlite("Filename=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static PurchaseConfirmationController CreateController(
        EventDbContext db,
        string configuredToken = Token,
        string suppliedToken = Token,
        string operatorToken = OperatorToken)
    {
        var values = new Dictionary<string, string>();
        if (configuredToken != null)
            values["PURCHASE_CONFIRMATIONS:READ_TOKEN"] = configuredToken;
        if (operatorToken != null)
            values["PURCHASE_CONFIRMATIONS:OPERATOR_TOKEN"] = operatorToken;
        var controller = new PurchaseConfirmationController(
            db,
            new ConfigurationBuilder().AddInMemoryCollection(values).Build())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        if (suppliedToken != null)
            controller.Request.Headers.Authorization = $"Bearer {suppliedToken}";
        return controller;
    }

    private static PurchaseConfirmationDelivery Row(
        string reference,
        DateTime? failedAt = null,
        DateTime? sentAt = null,
        string payload = "{}",
        string lastError = null) => new()
    {
        Reference = reference,
        Recipient = "secret.buyer@example.test",
        Locale = "de-DE",
        Payload = payload,
        CreatedAt = DateTime.UtcNow.AddHours(-3),
        NextAttemptAt = DateTime.UtcNow.AddHours(-3),
        FailedAt = failedAt,
        SentAt = sentAt,
        Attempts = 4,
        LastError = lastError
    };

    [Test]
    public async Task ParkedListHidesRecipientAndScrubsAddressesFromLastError()
    {
        await using var db = await CreateDb();
        db.PurchaseConfirmationDeliveries.AddRange(
            Row(
                "parkedONE",
                failedAt: DateTime.UtcNow,
                lastError: "[smtp_rejected_recipient] SmtpFailedRecipientException: Mailbox unavailable. The server response was: 550 <secret.buyer@example.test> no such user"),
            Row("stillRetrying"),
            Row("alreadySent", sentAt: DateTime.UtcNow));
        await db.SaveChangesAsync();

        var result = await CreateController(db).Parked();

        var list = ((IEnumerable<PurchaseConfirmationController.ParkedConfirmation>)((OkObjectResult)result).Value).ToList();
        Assert.That(list, Has.Count.EqualTo(1));
        Assert.That(list[0].Reference, Is.EqualTo("parkedONE"));
        Assert.That(list[0].FailureReason, Is.EqualTo("smtp_rejected_recipient"));
        Assert.That(list[0].Attempts, Is.EqualTo(4));
        Assert.That(list[0].LastError, Does.Not.Contain("example.test"));
        Assert.That(list[0].LastError, Does.Contain("[email]"));
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(list);
        Assert.That(json, Does.Not.Contain("secret.buyer"));
        Assert.That(json, Does.Not.Contain("de-DE"));
        Assert.That(json.ToLowerInvariant(), Does.Not.Contain("payload"));
    }

    [Test]
    public void Sanitize_TruncatesTo500Characters()
    {
        Assert.That(
            PurchaseConfirmationController.Sanitize(new string('a', 900)),
            Has.Length.EqualTo(500));
    }

    [Test]
    public async Task ParkedLimitsNewestFirstAndSupportsLegacyErrors()
    {
        await using var db = await CreateDb();
        db.PurchaseConfirmationDeliveries.AddRange(
            Row("old", DateTime.UtcNow.AddHours(-1)),
            Row("new", DateTime.UtcNow, lastError: "Legacy: buyer+old@example.test"));
        await db.SaveChangesAsync();

        var result = (OkObjectResult)await CreateController(db).Parked(1);
        var row = ((IEnumerable<PurchaseConfirmationController.ParkedConfirmation>)result.Value).Single();
        Assert.That(row.Reference, Is.EqualTo("new"));
        Assert.That(row.FailureReason, Is.Null);
        Assert.That(row.LastError, Is.EqualTo("Legacy: [email]"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RequeueResetsUnsentRow(bool parked)
    {
        await using var db = await CreateDb();
        var original = Row("parkedTWO", parked ? DateTime.UtcNow : null, lastError: "[smtp_error] error");
        original.NextAttemptAt = DateTime.UtcNow.AddMinutes(30);
        db.PurchaseConfirmationDeliveries.Add(original);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.That(await CreateController(db, suppliedToken: OperatorToken).Requeue("parkedTWO"), Is.TypeOf<NoContentResult>());

        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.FailedAt, Is.Null);
        Assert.That(row.Attempts, Is.EqualTo(0));
        Assert.That(row.LastError, Is.Null);
        Assert.That(row.CreatedAt, Is.EqualTo(original.CreatedAt));
        Assert.That(row.Payload, Is.EqualTo(original.Payload));
        Assert.That(row.NextAttemptAt, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromSeconds(30)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RequeueInvalidatesExpiredWorkerBeforeLateResult(bool success)
    {
        await using var db = await CreateDb();
        db.PurchaseConfirmationDeliveries.Add(Row("expired"));
        await db.SaveChangesAsync();
        var sender = new Mock<IPurchaseConfirmationEmailSender>();
        var controller = CreateController(db, suppliedToken: OperatorToken);
        IActionResult result = null;
        sender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PaymentEvent>(), "expired", default))
            .Returns(async () =>
            {
                await db.PurchaseConfirmationDeliveries.ExecuteUpdateAsync(u =>
                    u.SetProperty(r => r.LeaseUntil, DateTime.UtcNow.AddSeconds(-1)));
                result = await controller.Requeue("expired");
                if (!success)
                    throw new PurchaseConfirmationException("invalid_payload", "late failure");
            });
        var worker = new PurchaseConfirmationDeliveryService(db, sender.Object, null,
            NullLogger<PurchaseConfirmationDeliveryService>.Instance);

        await worker.ProcessOneAsync();

        Assert.That(result, Is.TypeOf<NoContentResult>());
        var row = await db.PurchaseConfirmationDeliveries.AsNoTracking().SingleAsync();
        Assert.That(row.SentAt, Is.Null);
        Assert.That(row.FailedAt, Is.Null);
        Assert.That(row.Payload, Is.EqualTo("{}"));
        Assert.That(row.LastError, Is.Null);
        Assert.That(row.Attempts, Is.Zero);
        Assert.That(row.LeaseId, Is.Null);
        Assert.That(row.LeaseUntil, Is.Null);
    }

    [Test]
    public async Task RequeueRejectsUnknownSentAndPayloadlessRows()
    {
        await using var db = await CreateDb();
        var leased = Row("leased");
        leased.LeaseUntil = DateTime.UtcNow.AddMinutes(1);
        db.PurchaseConfirmationDeliveries.AddRange(
            leased,
            Row("sentRow", sentAt: DateTime.UtcNow),
            Row("noPayload", failedAt: DateTime.UtcNow, payload: null));
        await db.SaveChangesAsync();
        var controller = CreateController(db, suppliedToken: OperatorToken);

        Assert.That(await controller.Requeue("leased"), Is.TypeOf<ConflictResult>());
        Assert.That(await controller.Requeue("missing"), Is.TypeOf<NotFoundResult>());
        Assert.That(await controller.Requeue("sentRow"), Is.TypeOf<ConflictResult>());
        Assert.That(await controller.Requeue("noPayload"), Is.TypeOf<ConflictResult>());
    }

    [Test]
    public async Task ReadAndOperatorTokensAreNotInterchangeable()
    {
        await using var db = await CreateDb();
        Assert.That(await CreateController(db).Requeue("x"), Is.TypeOf<UnauthorizedResult>());
        var writer = CreateController(db, suppliedToken: OperatorToken);
        Assert.That(await writer.Parked(), Is.TypeOf<UnauthorizedResult>());
        Assert.That(await writer.Get("p", "1"), Is.TypeOf<UnauthorizedResult>());
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("short")]
    public async Task RequeueWithoutOperatorTokenReturns503AndReadsStillWork(string configured)
    {
        await using var db = await CreateDb();
        var controller = CreateController(db, operatorToken: configured);
        Assert.That((await controller.Requeue("x") as StatusCodeResult)?.StatusCode, Is.EqualTo(503));
        Assert.That(await controller.Parked(), Is.TypeOf<OkObjectResult>());
    }

    [Test]
    public async Task StatusWithBearerAndMissingConfigurationReturns503()
    {
        var controller = CreateController(null, configuredToken: null);
        Assert.That((await controller.Get("p", "1") as StatusCodeResult)?.StatusCode, Is.EqualTo(503));
    }

    [Test]
    public async Task OperatorEndpointsRequireTheToken()
    {
        await using var db = await CreateDb();

        foreach (var supplied in new string[] { null, "wrong" + Token })
        {
            var controller = CreateController(db, suppliedToken: supplied);
            Assert.That(await controller.Parked(), Is.TypeOf<UnauthorizedResult>());
            Assert.That(await controller.Requeue("x"), Is.TypeOf<UnauthorizedResult>());
            Assert.That(await controller.Get("p", "1", "t"), Is.TypeOf<UnauthorizedResult>());
        }

        foreach (var configured in new string[] { null, "", "short" })
        {
            var controller = CreateController(db, configuredToken: configured);
            Assert.That((await controller.Parked() as StatusCodeResult)!.StatusCode, Is.EqualTo(503));
            Assert.That((await controller.Get("p", "1", "t") as StatusCodeResult)!.StatusCode, Is.EqualTo(503));
        }
    }
}
