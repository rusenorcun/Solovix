using Solovix.Core.Control;
using Solovix.Core.Models;
using Xunit;

namespace Solovix.Core.Tests;

public sealed class LogQueriesTests
{
    private static LifecycleLogEntry E(int minute, string evt = "x")
        => new(new DateTimeOffset(2026, 12, 16, 10, minute, 0, TimeSpan.Zero), "system", evt, null, null, null, null, null, $"m{minute}");

    [Fact]
    public void Tail_ReturnsNewestN_InChronologicalOrder_WhateverTheInputOrder()
    {
        var newestFirst = new[] { E(5), E(4), E(3), E(2), E(1) }; // LogStore order
        var r = LogQueries.Apply(newestFirst, new LogQuery(Tail: 2));
        Assert.Equal(["m4", "m5"], r.Select(e => e.Details));
    }

    [Fact]
    public void Since_And_Outcome_Filter()
    {
        var items = new[] { E(1, "load"), E(2, "unload"), E(3, "load") };
        var r = LogQueries.Apply(items, new LogQuery(Tail: 0, Since: E(1).TimestampUtc, Outcome: "load"));
        Assert.Equal(["m3"], r.Select(e => e.Details));
    }
}
