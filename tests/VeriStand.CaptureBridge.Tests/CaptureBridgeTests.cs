using System;
using System.IO;
using System.Text;
using System.Text.Json;
using VeriStand.CaptureBridge;
using Xunit;

namespace VeriStand.CaptureBridge.Tests;

public sealed class CaptureBridgeTests : IDisposable
{
    private readonly string _tempRoot;

    public CaptureBridgeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vs-bridge-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void EmitFromPointer_Writes_MprrOperatorTriggerV1_Milestones_11_And_12_Jsonl()
    {
        var runDir = Path.Combine(_tempRoot, "run-20261230-150000");
        Directory.CreateDirectory(runDir);
        var pointerPath = Path.Combine(_tempRoot, OperatorTriggerStep.PointerFileName);
        File.WriteAllText(
            pointerPath,
            JsonSerializer.Serialize(new { active = true, runDir }),
            Encoding.UTF8);

        var tStart = DateTimeOffset.Parse("2026-12-30T15:00:01.250Z");
        var tStop = DateTimeOffset.Parse("2026-12-30T15:00:06.750Z");

        var startRec = OperatorTriggerStep.EmitFromPointer(
            pointerPath,
            OperatorMilestone.Start,
            triggerId: "vs-trig-start-01",
            testId: "HIL-TORQUE-42",
            label: "Torque Ramp Start",
            timestampUtc: tStart,
            requiredCaptureRoot: _tempRoot);

        var stopRec = OperatorTriggerStep.EmitFromPointer(
            pointerPath,
            OperatorMilestone.Stop,
            triggerId: "vs-trig-stop-01",
            testId: "HIL-TORQUE-42",
            label: "Torque Ramp Stop",
            timestampUtc: tStop,
            requiredCaptureRoot: _tempRoot);

        Assert.Equal(11, startRec.MilestoneId);
        Assert.Equal("OPERATOR-START", startRec.MilestoneName);
        Assert.Equal(12, stopRec.MilestoneId);
        Assert.Equal("OPERATOR-STOP", stopRec.MilestoneName);

        var lines = File.ReadAllLines(Path.Combine(runDir, OperatorTriggerStep.SidecarFileName), Encoding.UTF8);
        Assert.Equal(2, lines.Length);

        using var doc0 = JsonDocument.Parse(lines[0]);
        Assert.Equal("mprr/operator-trigger@1", doc0.RootElement.GetProperty("schema").GetString());
        Assert.Equal(11, doc0.RootElement.GetProperty("milestoneId").GetInt32());
        Assert.Equal("operator-trigger", doc0.RootElement.GetProperty("kind").GetString());
        Assert.Equal("2026-12-30T15:00:01.250Z", doc0.RootElement.GetProperty("emittedAtUtc").GetString());
        Assert.Equal("HIL-TORQUE-42", doc0.RootElement.GetProperty("testId").GetString());
    }

    [Fact]
    public void EmitFromPointer_FailsClosed_When_RunDir_Escapes_RequiredCaptureRoot_Or_Label_NonBmp()
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), "vs-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            var pointerPath = Path.Combine(_tempRoot, OperatorTriggerStep.PointerFileName);
            File.WriteAllText(pointerPath, JsonSerializer.Serialize(new { active = true, runDir = outsideDir }));

            Assert.Throws<InvalidOperationException>(() =>
                OperatorTriggerStep.EmitFromPointer(
                    pointerPath,
                    OperatorMilestone.Start,
                    triggerId: "escape-01",
                    requiredCaptureRoot: _tempRoot));

            var validRun = Path.Combine(_tempRoot, "run-bmp");
            Directory.CreateDirectory(validRun);
            // Astral plane emoji (surrogate pair in UTF-16) must fail closed per ADR-0107 BMP rule
            Assert.Throws<ArgumentException>(() =>
                OperatorTriggerStep.EmitToRunDirectory(
                    validRun,
                    OperatorMilestone.Start,
                    triggerId: "bmp-reject-01",
                    label: "Rocket \U0001F680 Non-BMP"));
        }
        finally
        {
            if (Directory.Exists(outsideDir))
            {
                Directory.Delete(outsideDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TdmsOperatorGroupStamper_RoundTrips_0x44_Timestamps_And_SdfSha256_Across_Segments()
    {
        var sdfPath = Path.Combine(_tempRoot, "HilBench.nivssdf");
        File.WriteAllText(sdfPath, "<SystemDefinition Version=\"2026.0\" />", Encoding.UTF8);
        var sdfSha = TdmsOperatorGroupStamper.ComputeFileSha256Hex(sdfPath);

        var tdmsPath = Path.Combine(_tempRoot, "VeriStandEmbeddedLog.tdms");
        var startUtc = DateTimeOffset.Parse("2026-12-30T15:10:00.125Z");
        var stopUtc = DateTimeOffset.Parse("2026-12-30T15:10:12.875Z");

        TdmsOperatorGroupStamper.StampOperatorMetadataSegment(
            tdmsPath,
            startUtc,
            stopUtc,
            testId: "VS-PCL-1000HZ",
            sdfSha256: sdfSha);

        var readback = TdmsOperatorGroupStamper.ReadOperatorMetadata(tdmsPath);
        Assert.Equal("/'System'", readback.GroupPath);
        Assert.NotNull(readback.StartUtc);
        Assert.NotNull(readback.StopUtc);
        Assert.True(Math.Abs((readback.StartUtc!.Value - startUtc).TotalMilliseconds) < 0.01);
        Assert.True(Math.Abs((readback.StopUtc!.Value - stopUtc).TotalMilliseconds) < 0.01);
        Assert.Equal("VS-PCL-1000HZ", readback.TestId);
        Assert.Equal(sdfSha, readback.SdfSha256);
    }
}
