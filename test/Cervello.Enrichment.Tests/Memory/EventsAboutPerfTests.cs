using System.Diagnostics;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Xunit;
using Xunit.Abstractions;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>
/// Contract 15.2 at production size (thousands of entities, about 2,000 events, about 32,000 statements): the events of an entity, through
/// participation OR an <c>about</c> link, read in well under a second. Everything is invented.
/// </summary>
public sealed class EventsAboutPerfTests(ITestOutputHelper output)
{
    [MemFact]
    public async Task Events_of_an_entity_with_about_links_read_fast_at_production_size()
    {
        await using var l = await TestLayer.CreateAsync();
        var sw = Stopwatch.StartNew();
        await BigLayer.BuildAsync(l, 2, 2000);
        var persons = new List<string>();
        await using (var c = await l.OpenAsync())
        await using (var cmd = new Npgsql.NpgsqlCommand("select id from mem.entity where kind = 'person' order by change_set, id limit 400", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) persons.Add(Wire.Id(Wire.Entity, r.GetGuid(0)));

        // 20 threads and 10 goals the events are about
        var topics = new JsonArray();
        for (var i = 0; i < 30; i++)
            topics.Add(new JsonObject
            {
                ["op"] = "assert", ["ref"] = "$t" + i,
                ["subject"] = new JsonObject { ["new"] = new JsonObject { ["kind"] = i < 20 ? "thread" : "goal", ["name"] = (i < 20 ? "Thread " : "Goal ") + i } },
                ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented topic " + i }, ["basis"] = "declared",
                ["evidence"] = new JsonArray(new JsonObject { ["kind"] = "operator_statement", ["wording"] = "topic " + i, ["said_at"] = "2026-12-01" }),
            });
        var tAns = await l.Remember(new JsonObject { ["idempotency_key"] = "perf-topics", ["operations"] = topics });
        var topicIds = tAns["results"]!.AsArray().Select(x => x!["entities"]!.AsArray()[0]!.GetValue<string>()).ToList();

        // 2,000 events, 3 participants and 1 about each, written 100 per change-set
        for (var b = 0; b < 20; b++)
        {
            var ops = new JsonArray();
            for (var k = 0; k < 100; k++)
            {
                var n = b * 100 + k;
                var day = new DateTime(2025, 1, 1).AddDays(n % 700);
                ops.Add(new JsonObject
                {
                    ["op"] = "event", ["key"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = $"ev_perf_{n:D5}" }, ["kind"] = "event",
                    ["occurred"] = new JsonObject { ["at"] = day.ToString("yyyy-MM-dd'T'10:00"), ["precision"] = "minute" },
                    ["title"] = "Invented event " + n, ["summary"] = "invented summary " + n,
                    ["participants"] = new JsonArray(persons[n % 400], persons[(n * 7 + 1) % 400], persons[(n * 13 + 2) % 400]),
                    ["about"] = new JsonArray(topicIds[n % 30]),
                    ["evidence"] = new JsonArray(new JsonObject { ["kind"] = "operator_statement", ["wording"] = "logged " + n, ["said_at"] = "2026-12-01" }),
                });
            }
            var ans = await l.Remember(new JsonObject { ["idempotency_key"] = "perf-events-" + b, ["operations"] = ops });
            Assert.Equal("committed", ans["status"]!.GetValue<string>());
        }
        var statements = await l.Scalar<long>("select count(*) from mem.statement");
        var entities = await l.Scalar<long>("select count(*) from mem.entity");
        var events = await l.Scalar<long>("select count(distinct event) from mem.event_version");
        output.WriteLine($"layer built: {entities} entities, {events} events, {statements} statements, {sw.Elapsed.TotalSeconds:F1} s");
        Assert.InRange(statements, 30000, 40000);
        Assert.InRange(events, 2000, 2000);

        var from = new DateTime(2024, 1, 1); var to = new DateTime(2027, 1, 1);
        await l.Memory.EventsAsync(persons[0], from, to, null, null, 101, true, default);   // warm-up: connection, plan cache

        async Task<(TimeSpan, int)> Best(string? entity, int limit)
        {
            var best = TimeSpan.MaxValue; var count = 0;
            for (var i = 0; i < 3; i++)
            {
                var t = Stopwatch.StartNew();
                var rows = await l.Memory.EventsAsync(entity, from, to, null, null, limit, true, default);
                t.Stop();
                if (t.Elapsed < best) best = t.Elapsed;
                count = rows.Count;
            }
            return (best, count);
        }
        var (person, pc) = await Best(persons[5], 101);
        output.WriteLine($"EventsAsync(person, limit 101): {person.TotalMilliseconds:F0} ms, {pc} events");
        var (thread, tc) = await Best(topicIds[3], 101);
        output.WriteLine($"EventsAsync(thread via about, limit 101): {thread.TotalMilliseconds:F0} ms, {tc} events");
        var (all, ac) = await Best(null, 101);
        output.WriteLine($"EventsAsync(no entity, limit 101): {all.TotalMilliseconds:F0} ms, {ac} events");
        Assert.Equal(67, tc);       // 2,000 events spread over 30 topics: topic 3 gets n = 3, 33, ... 1983

        // recall of a thread counts the events about it
        var t0 = Stopwatch.StartNew();
        var rec = await l.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray(topicIds[3]) }, default);
        output.WriteLine($"RecallAsync(thread): {t0.Elapsed.TotalMilliseconds:F0} ms, events.total {rec["entities"]![0]!["events"]!["total"]}");
        Assert.Equal(67, rec["entities"]![0]!["events"]!["total"]!.GetValue<int>());

        Assert.True(person < TimeSpan.FromMilliseconds(800), $"person events took {person.TotalMilliseconds:F0} ms");
        Assert.True(thread < TimeSpan.FromMilliseconds(800), $"thread events took {thread.TotalMilliseconds:F0} ms");
        Assert.True(all < TimeSpan.FromMilliseconds(800), $"all events took {all.TotalMilliseconds:F0} ms");
    }
}
