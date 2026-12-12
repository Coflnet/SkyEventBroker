using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.EventBroker.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Coflnet.Sky.EventBroker.Controllers;

public class TargetsControllerTests
{
    private SqliteConnection connection;
    private EventDbContext db;

    [SetUp]
    public async Task SetUp()
    {
        connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task UpdateOnlyChangesEditableFieldsForTheOwner()
    {
        var stored = new NotificationTarget { UserId = "owner", UseCount = 8, Name = "original" };
        db.NotificationTargets.Add(stored);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var controller = new TargetsController(db, null);
        var update = new NotificationTarget
        {
            Id = stored.Id, UserId = "different-user", UseCount = 0, Name = "edited",
            Type = NotificationTarget.TargetType.DiscordWebhook,
            Target = "https://discord.com/api/webhooks/123/test-token",
            When = NotificationTarget.NotifyWhen.ALWAYS
        };

        var denied = Assert.ThrowsAsync<CoflnetException>(() => controller.UpdateNotification("different-user", update));
        Assert.That(denied.Slug, Is.EqualTo("not_found"));
        Assert.That((await db.NotificationTargets.SingleAsync()).Name, Is.EqualTo("original"));

        await controller.UpdateNotification("owner", update);
        var saved = await db.NotificationTargets.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(saved.UserId, Is.EqualTo("owner"));
            Assert.That(saved.UseCount, Is.EqualTo(8));
            Assert.That(saved.Name, Is.EqualTo(update.Name));
            Assert.That(saved.Type, Is.EqualTo(update.Type));
            Assert.That(saved.Target, Is.EqualTo(update.Target));
            Assert.That(saved.When, Is.EqualTo(update.When));
        });
    }

    [Test]
    public async Task TestNotificationValidatesTheStoredDestination()
    {
        var stored = new NotificationTarget
        {
            UserId = "owner", Type = NotificationTarget.TargetType.DiscordWebhook, Target = "https://example.test/"
        };
        db.NotificationTargets.Add(stored);
        await db.SaveChangesAsync();
        var controller = new TargetsController(db, null);

        var error = Assert.ThrowsAsync<CoflnetException>(() => controller.SendTestNotification("owner",
            new NotificationTarget { Id = stored.Id, Target = "https://discord.com/api/webhooks/123/test-token" }));

        Assert.That(error.Slug, Is.EqualTo("invalid_webhook"));
    }

    [Test]
    public async Task SubscriptionsRejectTargetsOwnedByAnotherUser()
    {
        var stored = new NotificationTarget { UserId = "other-user" };
        var subscription = new Subscription { UserId = "owner", SourceType = "Any" };
        db.NotificationTargets.Add(stored);
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync();
        var controller = new SubscriptionsController(db);
        var update = new PublicSubscription { Targets = [new() { Id = stored.Id }] };

        var createDenied = Assert.ThrowsAsync<CoflnetException>(() => controller.CreateSubscription("owner", update));
        Assert.That(createDenied.Slug, Is.EqualTo("not_found"));
        update.Id = subscription.Id;
        var updateDenied = Assert.ThrowsAsync<CoflnetException>(() => controller.UpdateSubscription("owner", update));
        Assert.That(updateDenied.Slug, Is.EqualTo("not_found"));
        Assert.That(await db.Set<TargetConnection>().CountAsync(), Is.Zero);
    }
}
