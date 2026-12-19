using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.EventBroker.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Coflnet.Sky.EventBroker.Controllers;

public class SubscriptionsControllerTests
{
    [TestCase(3)]
    [TestCase(10)]
    public async Task CreateAddsUpToThePerUserLimit(int limit)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        await using var db = new EventDbContext(new DbContextOptionsBuilder<EventDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var controller = new SubscriptionsController(db);
        var target = new NotificationTarget { UserId = "owner" };
        db.NotificationTargets.Add(target);
        await db.SaveChangesAsync();

        var subscription = new PublicSubscription { SourceType = SourceType.Bazaar, Targets = [new() { Id = target.Id }] };
        for (var i = 0; i < limit; i++)
            Assert.That((await controller.CreateSubscription("owner", subscription, limit)).Value?.Id, Is.GreaterThan(0));

        Assert.That((await controller.CreateSubscription("owner", subscription, limit)).Result, Is.TypeOf<ConflictResult>());
        Assert.That(await db.Set<TargetConnection>().CountAsync(), Is.EqualTo(limit));

        Assert.That((await controller.CreateSubscription("other", new() { Targets = [] }, limit)).Value?.Id, Is.GreaterThan(0));
        Assert.That((await controller.CreateSubscription("owner", subscription)).Value?.Id, Is.GreaterThan(0));
        Assert.That(await db.Subscriptions.CountAsync(s => s.UserId == "owner"), Is.EqualTo(limit + 1));
    }
}
