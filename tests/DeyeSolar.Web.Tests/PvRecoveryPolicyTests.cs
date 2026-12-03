using System.Text.Json;
using DeyeSolar.Web.Services;

namespace DeyeSolar.Web.Tests;

public sealed class PvRecoveryPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 20, 20, 0, TimeSpan.Zero);

    [Fact]
    public void RetriesTheSameRangeAfterRestartAndEventuallyAdvancesPastAStubbornGap()
    {
        var initial = PvRecoveryPolicy.Select(Now, null, "provider-pinned");
        Assert.Equal(19, initial.Through.Hour);
        var first = PvRecoveryPolicy.Next(initial, Now, failed: true, supported: true);
        var retry = JsonSerializer.Deserialize<PvRecoveryCursor>(JsonSerializer.Serialize(first))!;
        Assert.Equal(first, PvRecoveryPolicy.Select(Now.AddMinutes(1), retry, "provider-pinned"));
        Assert.Equal(Now.AddMinutes(5), retry.NextAttempt);
        var second = PvRecoveryPolicy.Next(retry, retry.NextAttempt, failed: true, supported: true);
        Assert.Equal(TimeSpan.FromMinutes(10), second.NextAttempt - retry.NextAttempt);
        var third = PvRecoveryPolicy.Next(second, second.NextAttempt, failed: true, supported: true);
        Assert.Equal(TimeSpan.FromMinutes(20), third.NextAttempt - second.NextAttempt);
        var fourth = PvRecoveryPolicy.Next(third, third.NextAttempt, failed: true, supported: true);
        Assert.Equal(initial.Through.AddHours(-12), fourth.Through);
        Assert.Equal(0, fourth.Failures);
    }

    [Fact]
    public void OldSignedWorkerIsSnoozedAndAChangedConnectionUsesAFreshCursor()
    {
        var initial = PvRecoveryPolicy.Select(Now, null, "v1");
        var unsupported = PvRecoveryPolicy.Next(initial, Now, failed: false, supported: false);
        Assert.Equal(Now.AddHours(12), unsupported.NextAttempt);
        Assert.Equal(initial.Through, unsupported.Through);
        var newSource = PvRecoveryPolicy.Select(Now.AddMinutes(1), unsupported, "v2");
        Assert.Equal(Now.AddMinutes(1), newSource.NextAttempt);
        Assert.Equal("v2", newSource.Source);
    }

    [Fact]
    public void SweepCoversTwoMonthsAndWrapsAtNinetyDays()
    {
        var initial = PvRecoveryPolicy.Select(Now, null, "provider");
        var inside = initial with { Through = initial.Through.AddDays(-62) };
        Assert.Equal(inside, PvRecoveryPolicy.Select(Now, inside, "provider"));
        Assert.Equal(initial.Through, PvRecoveryPolicy.Select(Now, inside with { Through = initial.Through.AddDays(-90) }, "provider").Through);
    }
}
