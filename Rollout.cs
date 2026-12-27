using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

public sealed record Plan(int Revision, string Mode, int Percent, string? ApprovedBuild);
public sealed record Mismatch(int Members, Estimate Legacy, Estimate Extracted);

public sealed class Rollout
{
    private readonly object gate = new();
    private Plan current = new(0, "legacy", 0, null);
    private readonly HashSet<int> matched = [];
    private string? observedBuild;
    private Mismatch? firstDifference;
    private int comparisons, faults, dropped, fallbacks, pending;

    public Plan Read() { lock (gate) return current; }

    // A repeatable cohort across process restarts. The group key stays at the edge.
    public static int Bucket(string key)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(key));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % 100);
    }

    private bool Ready => matched.IsSupersetOf([19, 20, 21])
        && firstDifference is null && faults == 0 && dropped == 0 && pending == 0;

    public object Status()
    {
        lock (gate) return new
        {
            current.Revision, current.Mode, current.Percent, current.ApprovedBuild,
            observedBuild, comparisons, matchedBoundaries = matched.Order().ToArray(),
            firstDifference, faults, dropped, fallbacks, pending, ready = Ready
        };
    }

    public IResult Change(int expected, string mode, int percent)
    {
        lock (gate)
        {
            if (expected != current.Revision)
                return Results.Conflict(new { error = "Refresh GET /rollout before changing the plan." });
            if (mode is not ("legacy" or "shadow" or "canary") ||
                (mode == "canary" ? percent is < 1 or > 100 : percent != 0))
                return Results.BadRequest(new { error = "Use legacy or shadow at 0, canary at 1 to 100." });

            if (mode == "canary")
            {
                if (current.Mode == "legacy" || !Ready)
                    return Results.Conflict(new { error = "Pass a clean shadow window for 19, 20 and 21 first." });
            }
            else
            {
                matched.Clear();
                comparisons = faults = dropped = fallbacks = pending = 0;
                observedBuild = null;
                firstDifference = null;
            }
            current = new(current.Revision + 1, mode, percent, mode == "canary" ? observedBuild : null);
            return Results.Ok(current);
        }
    }

    public void Compare(Sample sample, RateReply? result)
    {
        lock (gate)
        {
            // A late comparison from a previous window cannot authorize a newer deployment.
            if (sample.Revision != current.Revision) return;
            pending--;
            if (result is null || (observedBuild is not null && observedBuild != result.Build))
            {
                faults++;
                return;
            }
            observedBuild = result.Build;
            comparisons++;
            if (sample.Expected != result.Price)
                firstDifference ??= new(sample.Members, sample.Expected, result.Price);
            else if (sample.Members is 19 or 20 or 21)
                matched.Add(sample.Members);
        }
    }

    public bool Reserve(int revision)
    {
        lock (gate)
        {
            if (revision != current.Revision) return false;
            pending++;
            return true;
        }
    }

    public void Drop(int revision)
    {
        lock (gate)
        {
            if (revision != current.Revision) return;
            pending--;
            dropped++;
        }
    }

    public void Fallback(int revision) { lock (gate) if (revision == current.Revision) fallbacks++; }
}
