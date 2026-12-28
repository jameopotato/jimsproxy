using System.Threading;
using HermesProxy;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// JimsProxy (#418): the latency the keepalive CMSG_PING reports, see <see cref="GameSessionData.LatencyForPing"/>.
/// It used to be a constant 0. A native client reports its measured round trip, and the server reads the field.
/// </summary>
public class PingLatencyTests
{
    [Fact]
    public void NoRoundTripMeasuredYet_ReportsZero()
    {
        Assert.Equal(0u, GameSessionData.LatencyForPing(-1));
    }

    [Theory]
    [InlineData(0L, 0u)]
    [InlineData(158L, 158u)]
    [InlineData(299L, 299u)]
    public void ReportsTheMeasuredRoundTrip(long rttMs, uint expected)
    {
        Assert.Equal(expected, GameSessionData.LatencyForPing(rttMs));
    }

    [Fact]
    public void HighRoundTripsAreReported()
    {
        // The spell-timing smoothing drops samples above 300 ms as outliers; the reported latency must not, or
        // high-ping players would report a stale or zero value.
        Assert.Equal(450u, GameSessionData.LatencyForPing(450));
        Assert.Equal(1200u, GameSessionData.LatencyForPing(1200));
    }

    [Fact]
    public void AbsurdValuesAreCapped()
    {
        Assert.Equal(60_000u, GameSessionData.LatencyForPing(5_000_000));
    }

    // Through the real ping and pong recording: a round trip above 300 ms is reported in the next ping, while the
    // spell timing still leaves it out as an outlier. Recorded after that filter, the next ping would carry 0.
    [Fact]
    public void ARoundTripAbove300Ms_IsReportedInTheNextPing()
    {
        var state = GameSessionData.CreateForTesting();
        Assert.Equal(0u, state.GetPingLatencyMs());

        state.RecordPingSent(0x80000001);
        Thread.Sleep(400);
        state.RecordPongReceived(0x80000001);

        Assert.InRange(state.GetPingLatencyMs(), 301u, 10_000u);
        Assert.Equal(0, state.GetSmoothedRttMs());
    }
}
