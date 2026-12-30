using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VeriStand.CaptureBridge;

public enum OperatorMilestone
{
    Start = 11,
    Stop = 12,
}

public sealed record OperatorTriggerEmission(
    [property: JsonPropertyName("schema")] string Schema,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("milestoneId")] int MilestoneId,
    [property: JsonPropertyName("milestoneName")] string MilestoneName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("sourceKind")] string SourceKind,
    [property: JsonPropertyName("epochMs")] long EpochMs,
    [property: JsonPropertyName("emittedAtUtc")] string EmittedAtUtc,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("timingTicks64")] long? TimingTicks64,
    [property: JsonPropertyName("testId")] string? TestId);

/// <summary>
/// Callable from NI VeriStand Stimulus Profile Real-Time / Host Sequences (.nivsseq) to emit
/// fail-closed mprr/operator-trigger@1 JSONL records (milestones 11 and 12) into the active
/// LabVIEW Benchmark Actor capture folder pointed to by active-capture-pointer.json.
/// </summary>
public static class OperatorTriggerStep
{
    public const string ContractSchema = "mprr/operator-trigger@1";
    public const string TriggerKind = "operator-trigger";
    public const string SidecarFileName = "operator-triggers.jsonl";
    public const string PointerFileName = "active-capture-pointer.json";

    private static readonly Regex TriggerIdRegex = new("^[A-Za-z0-9._:-]{1,80}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string ResolveActiveRunDirectory(string pointerJsonPath, string? requiredCaptureRoot = null)
    {
        if (string.IsNullOrWhiteSpace(pointerJsonPath))
        {
            throw new ArgumentException("Pointer file path is required.", nameof(pointerJsonPath));
        }

        var pointerInfo = new FileInfo(pointerJsonPath);
        if (!pointerInfo.Exists)
        {
            throw new FileNotFoundException("Active capture pointer file does not exist.", pointerJsonPath);
        }
        if ((pointerInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Refusing active-capture-pointer.json reached via reparse point / symlink.");
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(pointerInfo.FullName, Encoding.UTF8));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("active-capture-pointer.json root must be a JSON object.");
        }

        if (root.TryGetProperty("active", out var activeProp) && activeProp.ValueKind == JsonValueKind.False)
        {
            throw new InvalidOperationException("Capture session is marked inactive in active-capture-pointer.json.");
        }

        string? runDir = null;
        foreach (var candidateKey in new[] { "runDir", "captureDir", "activeRunDir" })
        {
            if (root.TryGetProperty(candidateKey, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                runDir = prop.GetString();
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(runDir) || !Path.IsPathRooted(runDir))
        {
            throw new InvalidDataException("active-capture-pointer.json must contain a rooted runDir string.");
        }

        var dirInfo = new DirectoryInfo(runDir);
        if (!dirInfo.Exists)
        {
            throw new DirectoryNotFoundException($"Active capture run directory '{runDir}' does not exist.");
        }
        RejectAnyReparseAncestor(dirInfo);

        if (!string.IsNullOrWhiteSpace(requiredCaptureRoot))
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requiredCaptureRoot)) + Path.DirectorySeparatorChar;
            var runFull = Path.TrimEndingDirectorySeparator(dirInfo.FullName) + Path.DirectorySeparatorChar;
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!runFull.StartsWith(rootFull, cmp))
            {
                throw new InvalidOperationException($"Active runDir '{dirInfo.FullName}' escapes required capture root '{requiredCaptureRoot}'.");
            }
        }

        return dirInfo.FullName;
    }

    public static OperatorTriggerEmission EmitFromPointer(
        string pointerJsonPath,
        OperatorMilestone milestone,
        string triggerId,
        string? testId = null,
        string? label = null,
        string sourceKind = "veristand-stimulus-profile",
        DateTimeOffset? timestampUtc = null,
        string? requiredCaptureRoot = null)
    {
        var runDir = ResolveActiveRunDirectory(pointerJsonPath, requiredCaptureRoot);
        return EmitToRunDirectory(runDir, milestone, triggerId, testId, label, sourceKind, timestampUtc);
    }

    public static OperatorTriggerEmission EmitToRunDirectory(
        string runDirectory,
        OperatorMilestone milestone,
        string triggerId,
        string? testId = null,
        string? label = null,
        string sourceKind = "veristand-stimulus-profile",
        DateTimeOffset? timestampUtc = null)
    {
        if (string.IsNullOrWhiteSpace(runDirectory))
        {
            throw new ArgumentException("Run directory is required.", nameof(runDirectory));
        }

        var dirInfo = new DirectoryInfo(runDirectory);
        if (!dirInfo.Exists)
        {
            throw new DirectoryNotFoundException($"Capture run directory '{runDirectory}' does not exist.");
        }
        RejectAnyReparseAncestor(dirInfo);

        if (string.IsNullOrWhiteSpace(triggerId) || !TriggerIdRegex.IsMatch(triggerId))
        {
            throw new ArgumentException("triggerId must match ^[A-Za-z0-9._:-]{1,80}$.", nameof(triggerId));
        }

        if (string.IsNullOrWhiteSpace(sourceKind) || sourceKind.Trim().Length > 80)
        {
            throw new ArgumentException("sourceKind must be 1..80 non-whitespace characters.", nameof(sourceKind));
        }

        if (testId is not null && (testId.Length == 0 || testId.Length > 80))
        {
            throw new ArgumentException("testId must be null or 1..80 characters.", nameof(testId));
        }

        var (milestoneId, milestoneName) = milestone switch
        {
            OperatorMilestone.Start => (11, "OPERATOR-START"),
            OperatorMilestone.Stop => (12, "OPERATOR-STOP"),
            _ => throw new ArgumentOutOfRangeException(nameof(milestone), milestone, "Unsupported operator milestone."),
        };

        var effectiveLabel = string.IsNullOrWhiteSpace(label) ? milestoneName : label.Trim();
        if (effectiveLabel.Length > 80)
        {
            throw new ArgumentException("Marker label must not exceed 80 characters.", nameof(label));
        }
        foreach (char ch in effectiveLabel)
        {
            if (char.IsSurrogate(ch) || char.IsControl(ch))
            {
                throw new ArgumentException("Marker label must contain printable Basic Multilingual Plane (BMP) characters only.", nameof(label));
            }
        }

        var instant = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var record = new OperatorTriggerEmission(
            Schema: ContractSchema,
            Id: triggerId,
            MilestoneId: milestoneId,
            MilestoneName: milestoneName,
            Kind: TriggerKind,
            SourceKind: sourceKind.Trim(),
            EpochMs: instant.ToUnixTimeMilliseconds(),
            EmittedAtUtc: instant.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            Label: effectiveLabel,
            TimingTicks64: Stopwatch.GetTimestamp(),
            TestId: testId);

        var sidecarPath = Path.Combine(dirInfo.FullName, SidecarFileName);
        if (File.Exists(sidecarPath) && (File.GetAttributes(sidecarPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Refusing to append to symlinked operator-triggers.jsonl.");
        }

        var lineBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, CompactJson) + "\n");
        using var fs = new FileStream(sidecarPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        fs.Write(lineBytes, 0, lineBytes.Length);
        fs.Flush(flushToDisk: true);

        return record;
    }

    private static void RejectAnyReparseAncestor(DirectoryInfo dir)
    {
        DirectoryInfo? cur = dir;
        while (cur is not null && cur.Exists)
        {
            if ((cur.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"Refusing capture path traversing reparse point '{cur.FullName}'.");
            }
            cur = cur.Parent;
        }
    }
}
