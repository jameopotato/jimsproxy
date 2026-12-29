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
        long before = Environment.TickCount64 - Time.ApplicationStartTickCount;
        uint value = Time.GetMSTime();
        long after = Environment.TickCount64 - Time.ApplicationStartTickCount;

        Assert.InRange(value, (uint)before, (uint)after);
    }
}
