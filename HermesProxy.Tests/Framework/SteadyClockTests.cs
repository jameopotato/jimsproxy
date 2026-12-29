using System;
using Xunit;

namespace HermesProxy.Tests.Framework;

/// <summary>
/// Time.GetMSTime, the proxy's "milliseconds since start". It was the difference of two readings
/// of the PC's date and time, so a step of that clock during a session (a time sync, a manual
/// change) shifted everything stamped with it afterwards: the cast times written into spell
/// packets, the auto shot timing, the window that drops a duplicate failure packet. It now counts
/// on the system's steady tick, which cannot be stepped.
///
/// A test cannot step the PC's clock. This pins the source of the count instead.
/// </summary>
public class SteadyClockTests
{
    [Fact]
    public void GetMSTime_CountsOnTheSteadyTick()
    {
        // The start is read before any tick. Reading it is what sets it when this test is the
        // first user of the class, and a tick read before that is earlier than the start. The
        // first form of this test read the tick first, and failed on a build server with a
        // range of 4294967295 to 0: its "before" was -1.
        long start = Time.ApplicationStartTickCount;

        long before = Environment.TickCount64 - start;
        uint value = Time.GetMSTime();
        long after = Environment.TickCount64 - start;

        Assert.InRange(value, (uint)before, (uint)after);
    }

    // The count starts at the start: a value from right after the first use is small, not a
    // negative difference wrapped to the top of the range.
    [Fact]
    public void GetMSTime_IsNotBeforeItsStart()
    {
        uint value = Time.GetMSTime();
        long sinceStart = Environment.TickCount64 - Time.ApplicationStartTickCount;

        Assert.InRange(value, 0u, (uint)sinceStart);
    }
}
