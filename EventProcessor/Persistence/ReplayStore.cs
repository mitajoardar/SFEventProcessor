using System.Text.Json.Nodes;

namespace LoanEventProcessor.Persistence;

/// <summary>
/// Minimal file-based checkpoint of the last successfully processed CometD
/// replay ID. Not production-durable - local container disk does not survive
/// a restart. No locking/atomicity around the file write; fine for the
/// current single-threaded, single-event-at-a-time processing model.
/// </summary>
internal sealed class ReplayStore
{
    private readonly string _path;

    public ReplayStore(string path)
    {
        _path = path;
    }

    /// <summary>
    /// Reads the checkpointed replay ID from disk. Returns -1 (Salesforce
    /// Streaming API convention for "subscribe to new events only from now
    /// on") if the file is missing or unparseable. -2 (all retained events,
    /// subject to the org's retention window) would be used for a first-run
    /// backfill, but is not currently wired to any config/env var.
    /// </summary>
    public long Get()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return -1;
            }

            var json = File.ReadAllText(_path);
            var node = JsonNode.Parse(json);
            var replayId = node?["replayId"]?.GetValue<long>();
            return replayId ?? -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Overwrites the checkpoint file with the given replay ID.</summary>
    public void Set(long replayId)
    {
        var json = new JsonObject { ["replayId"] = replayId }.ToJsonString();
        File.WriteAllText(_path, json);
    }
}
