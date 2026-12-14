using OmlCli.Warm;

namespace OmlCli.Tests.Shared;

// WarmWorker.AfterWarmUp: what a worker does once its warm-up (and so its self-test) is over.
public class WarmWorkerVerdictTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_recorded_self_test_serves_whether_or_not_a_stop_was_asked(bool stopping) =>
        Assert.Equal(WarmWorker.WarmUpVerdict.Serve, WarmWorker.AfterWarmUp(true, stopping));

    [Fact]
    public void An_unrecorded_self_test_while_stopping_gives_no_verdict() =>
        Assert.Equal(WarmWorker.WarmUpVerdict.NoVerdict, WarmWorker.AfterWarmUp(false, true));

    [Fact]
    public void An_unrecorded_self_test_otherwise_records_the_failure() =>
        Assert.Equal(WarmWorker.WarmUpVerdict.Failed, WarmWorker.AfterWarmUp(false, false));
}
