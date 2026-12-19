using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Coflnet.Sky.EventBroker.Models;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using Coflnet.Sky.Core;
using System;
using System.ComponentModel.DataAnnotations;
using System.Data;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace Coflnet.Sky.EventBroker.Controllers
{
    [ApiController]
    [Route("[controller]")]
    public class SubscriptionsController : ControllerBase
    {
        private EventDbContext context;

        /// <summary>
        /// Creates a new instance of <see cref="NotificationTarget"/>
        /// </summary>
        /// <param name="context"></param>
        public SubscriptionsController(EventDbContext context)
        {
            this.context = context;
        }
        [HttpGet]
        public async Task<IEnumerable<PublicSubscription>> GetSubscriptions(string userId)
        {
            var dbVersion = await context.Subscriptions.Where(n => n.UserId == userId).Include(s=>s.Targets).ThenInclude(t=>t.Target).ToListAsync();
            return dbVersion.Select(s => new PublicSubscription(s));
        }
        /// <summary>Adds a subscription for a user, enforcing the calling service's limit when provided.</summary>
        /// <param name="userId">Subscription owner.</param>
        /// <param name="target">Subscription to create.</param>
        /// <param name="limit">Maximum subscriptions allowed for this user, supplied by the calling service.</param>
        [HttpPost]
        [ProducesResponseType(typeof(PublicSubscription), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<PublicSubscription>> CreateSubscription(string userId, [FromBody] PublicSubscription target,
            [FromQuery, Range(1, int.MaxValue)] int? limit = null)
        {
            if (limit == null)
                return await InsertSubscription(userId, target);

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // CockroachDB serializes the count and insertion across replicas, rejecting conflicting transactions.
                    await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                    if (await context.Subscriptions.CountAsync(s => s.UserId == userId) >= limit.Value)
                        return Conflict();

                    var subscription = await InsertSubscription(userId, target);
                    await transaction.CommitAsync();
                    return subscription;
                }
                catch (Exception e) when (attempt < 2 && e.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure })
                {
                    context.ChangeTracker.Clear();
                }
            }
        }

        private async Task<PublicSubscription> InsertSubscription(string userId, PublicSubscription target)
        {
            var subscription = new Subscription()
            {
                SourceType = target.SourceType.ToString(),
                UserId = userId,
                SourceSubIdRegex = target.SourceSubIdRegex,
                Targets = target.Targets.Select(t => new TargetConnection()
                {
                    Target = GetOwnedTarget(userId, t.Id),
                    Priority = t.Priority
                }).ToList()
            };
            context.Subscriptions.Add(subscription);
            await context.SaveChangesAsync();
            return new PublicSubscription(subscription);
        }
        [HttpDelete]
        public async Task DeleteSubscription(string userId, [FromBody] PublicSubscription target)
        {
            var current = await context.Subscriptions.Include(s=>s.Targets).FirstAsync(t=>t.Id == target.Id);
            if (current == null)
                return;
            AssertSameUser(userId, current);
            context.Subscriptions.Remove(current);
            foreach (var item in current.Targets)
            {
                context.Remove(item);
            }
            await context.SaveChangesAsync();
        }
        [HttpPut]
        public async Task<PublicSubscription> UpdateSubscription(string userId, [FromBody] PublicSubscription target)
        {
            var current = await context.Subscriptions.Include(s=>s.Targets).ThenInclude(t=>t.Target).FirstOrDefaultAsync(t=>t.Id == target.Id);
            if (current == null)
                return null;
            AssertSameUser(userId, current);
            foreach (var item in target.Targets)
            {
                AddOrUpdateTarget(userId, current, item);
            }
            // remove targets
            foreach (var item in current.Targets.ToList())
            {
                if (!target.Targets.Any(t=>t.Id == item.Target?.Id))
                {
                    current.Targets.Remove(item);
                }
            }
            context.Subscriptions.Update(current);
            await context.SaveChangesAsync();
            return new PublicSubscription(current);
        }

        private void AddOrUpdateTarget(string userId, Subscription current, PublicSubscription.TargetLink item)
        {
            var currentTarget = current.Targets.FirstOrDefault(t => t.Target?.Id == item.Id && t.Target.UserId == userId);
            if (currentTarget == null)
            {
                // add new target
                current.Targets.Add(new TargetConnection()
                {
                    Target = GetOwnedTarget(userId, item.Id),
                    Priority = item.Priority,
                    IsDisabled = item.IsDisabled
                });
            }
            else
            {
                // update existing target
                currentTarget.Priority = item.Priority;
                currentTarget.IsDisabled = item.IsDisabled;
            }
        }

        private NotificationTarget GetOwnedTarget(string userId, int id)
        {
            return context.NotificationTargets.FirstOrDefault(t => t.UserId == userId && t.Id == id)
                ?? throw new CoflnetException("not_found", "Target not found");
        }

        private static void AssertSameUser(string userId, Subscription current)
        {
            if (current.UserId != userId)
                throw new CoflnetException("not_authorized", "You are not allowed to edit this subscription");
        }
    }
}
