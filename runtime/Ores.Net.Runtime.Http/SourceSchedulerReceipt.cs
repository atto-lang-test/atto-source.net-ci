using Microsoft.Win32.SafeHandles;
using System.Text.Json;

namespace Ores.Net.Runtime.Http;

/// <summary>Opt-in trusted launcher diagnostics. The output descriptor is
/// created exclusively by the host and never exposed to guest code. Final
/// serialization occurs after all managed dispatch carriers have joined.</summary>
internal sealed class SourceSchedulerReceipt(SafeFileHandle descriptor) : IDisposable
{
    internal static SourceSchedulerReceipt? OpenConfigured()
    {
        string? path = Environment.GetEnvironmentVariable("ATTO_SCHEDULER_RECEIPT");
        if (path is null) return null;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("ATTO_SCHEDULER_RECEIPT must be an absolute new file path");
        // CreateNew rejects an existing name, including a symlink; do not
        // truncate an existing artifact. The host chooses this path.
        return new SourceSchedulerReceipt(File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, FileOptions.Asynchronous));
    }

    internal async Task WriteAsync(ActorDispatchTopology startup, ActorDispatchTopology final,
        bool completed, int actors, int watches, Exception? reactorError)
    {
        var domains = new (string Name, ActorPoolSnapshot? Startup, ActorPoolSnapshot? Final)[]
        {
            ("control", startup.Control, final.Control),
            ("shared", startup.Shared, final.Shared),
            ("isolated", startup.Isolated, final.Isolated),
        };
        bool drained = completed && actors == 0 && watches == 0 && reactorError is null &&
            domains.All(domain => domain.Final is null || (domain.Final.Queued == 0 && domain.Final.Running == 0)) &&
            final.Untrusted.Queued == 0 && final.Untrusted.Running == 0;
        using var memory = new MemoryStream();
        using (var json = new Utf8JsonWriter(memory, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("topology", final.Control is null ? "coarse-root-shared-isolated" : "split-control-shared-coarse-isolated");
            json.WriteString("carrier_id_kind", "managed_thread_id");
            json.WriteStartObject("configured");
            foreach (var domain in domains) json.WriteNumber(domain.Name, domain.Final?.Configured ?? 0);
            json.WriteEndObject();
            json.WriteStartObject("started");
            foreach (var domain in domains) json.WriteNumber(domain.Name, domain.Final?.Started ?? 0);
            json.WriteEndObject();
            json.WriteStartObject("startup_started");
            foreach (var domain in domains) json.WriteNumber(domain.Name, domain.Startup?.Started ?? 0);
            json.WriteEndObject();
            json.WriteStartObject("pools");
            foreach (var domain in domains)
            {
                json.WriteStartObject(domain.Name);
                WritePool(json, domain.Final);
                json.WriteEndObject();
            }
            json.WriteEndObject();
            json.WriteNumber("untrusted_started", final.Untrusted.Started);
            json.WriteBoolean("drained", drained);
            json.WriteStartObject("pending");
            json.WriteNumber("actors", actors);
            json.WriteNumber("reactor_watches_and_timers", watches);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        await RandomAccess.WriteAsync(descriptor, memory.ToArray(), fileOffset: 0).ConfigureAwait(false);
    }

    private static void WritePool(Utf8JsonWriter json, ActorPoolSnapshot? pool)
    {
        ActorCarrierSnapshot[] carriers = pool?.Carriers ?? [];
        json.WriteStartArray("carrier_ids");
        foreach (ActorCarrierSnapshot carrier in carriers) json.WriteNumberValue(carrier.Id);
        json.WriteEndArray();
        json.WriteStartArray("carriers");
        foreach (ActorCarrierSnapshot carrier in carriers)
        {
            json.WriteStartObject();
            json.WriteNumber("id", carrier.Id);
            json.WriteNumber("work_items", carrier.WorkItems);
            json.WriteNumber("io_polls", carrier.IoPolls);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteNumber("work_items", pool?.WorkItems ?? 0);
        json.WriteNumber("host_work_items", pool?.HostWorkItems ?? 0);
        json.WriteNumber("actor_work_items", pool?.ActorWorkItems ?? 0);
        json.WriteNumber("actor_wake_segments", pool?.ActorWakeSegments ?? 0);
        json.WriteNumber("faulted", pool?.Faulted ?? 0);
        json.WriteNumber("rejected", pool?.Rejected ?? 0);
        json.WriteNumber("steals", pool?.Steals ?? 0);
        json.WriteNumber("io_polls", pool?.IoPolls ?? 0);
        json.WriteNumber("peak_running", pool?.PeakRunning ?? 0);
        json.WriteNumber("running", pool?.Running ?? 0);
        json.WriteNumber("queued", pool?.Queued ?? 0);
    }

    public void Dispose() => descriptor.Dispose();
}
