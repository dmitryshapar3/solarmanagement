namespace DeyeSolar.Domain.Billing;

// Pure time and product policy; no database, transport or request state.
public static class BillingEntitlementPolicy
{
    public static TimeSpan MaximumStatusAge => TimeSpan.FromHours(1);
    public static bool HasPaidAccess(AppleSubscription subscription, DateTimeOffset now)
        => PaidAccessValidUntil(subscription, now) is not null;

    public static DateTimeOffset? PaidAccessValidUntil(AppleSubscription subscription, DateTimeOffset now)
    {
        if (subscription.IsFreeTrial || subscription.InvalidatedAt is not null || subscription.RevokedAt is not null
            || subscription.CheckedAt > now) return null;
        var paidUntil = subscription.Status switch
        {
            AppleSubscriptionStatus.Active => subscription.ExpiresAt,
            AppleSubscriptionStatus.BillingGracePeriod => subscription.GracePeriodExpiresAt,
            _ => null
        };
        var cacheUntil = subscription.CheckedAt + MaximumStatusAge;
        if (paidUntil is not { } end || end <= now || cacheUntil <= now) return null;
        return end < cacheUntil ? end : cacheUntil;
    }

    public static BillingAccess ResolveAccess(BillingAccount account, IEnumerable<AppleSubscription> subscriptions, DateTimeOffset now, BillingProductPolicy apple)
    {
        var active = subscriptions.Where(s => apple.Enabled && s.AppAccountToken == account.AppAccountToken
                && s.Environment == apple.Environment && apple.ProductIds.Contains(s.ProductId, StringComparer.Ordinal))
            .Select(s => new { Subscription = s, ValidUntil = PaidAccessValidUntil(s, now) })
            .Where(s => s.ValidUntil is not null).OrderByDescending(s => s.ValidUntil).FirstOrDefault();
        var operatorActive = account.OperatorPremiumGrantedAt is { } granted && granted <= now
            && (account.OperatorPremiumExpiresAt is null || account.OperatorPremiumExpiresAt > now);
        var operatorIndefinite = operatorActive && account.OperatorPremiumExpiresAt is null;
        // Shipped clients require an expiry for active access; use a rolling lease, not a stored expiration.
        DateTimeOffset? operatorUntil = operatorActive ? account.OperatorPremiumExpiresAt ?? now.AddHours(1) : null;
        var premium = active is not null || operatorUntil is not null;
        var trial = now >= account.TrialStartedAt && now < account.TrialEndsAt;
        var accessValidUntil = active?.ValidUntil;
        if (operatorUntil is { } end && (accessValidUntil is null || end > accessValidUntil)) accessValidUntil = end;
        if (trial && (accessValidUntil is null || account.TrialEndsAt > accessValidUntil)) accessValidUntil = account.TrialEndsAt;
        return new(premium ? "active" : trial ? "trial" : "expired", premium || trial,
            account.TrialEndsAt, active is null ? operatorUntil : active.Subscription.Status == AppleSubscriptionStatus.BillingGracePeriod
                ? active.Subscription.GracePeriodExpiresAt : active.Subscription.ExpiresAt,
            account.AppAccountToken, premium ? null : 1, apple.Enabled, now, accessValidUntil)
        {
            OperatorPremiumIndefinite = active is null && operatorIndefinite,
            EntitlementSource = active is not null ? "apple" : operatorUntil is not null ? "operator" : null,
            ProductId = active?.Subscription.ProductId,
            PlanPeriod = active is not null && apple.ProductPeriods.TryGetValue(active.Subscription.ProductId, out var period) ? period : null,
            AutoRenewEnabled = active?.Subscription.AutoRenewEnabled,
            RenewalAt = active?.Subscription.AutoRenewEnabled == true ? active.Subscription.RenewalAt : null,
            TrialDaysRemaining = trial ? (int)Math.Ceiling((account.TrialEndsAt - now).TotalDays) : 0
        };
    }

}
