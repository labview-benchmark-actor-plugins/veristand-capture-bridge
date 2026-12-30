using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace VeriStand.CaptureBridge;

public sealed record TdmsOperatorStampReadback(
    string GroupPath,
    DateTimeOffset? StartUtc,
    DateTimeOffset? StopUtc,
    string? TestId,
    string? SdfSha256);

/// <summary>
/// Appends a non-destructive little-endian NI TDMS v4713 metadata-only segment stamping
/// Operator.StartUtc (0x44), Operator.StopUtc (0x44), Operator.TestId (0x20), and
/// VeriStand.SdfSha256 (0x20) onto a VeriStand Embedded Data Logger TDMS group (default '/System').
/// </summary>
public static class TdmsOperatorGroupStamper
{
    public const uint TdmsVersion4713 = 4713;
    public const uint TocMetaDataAndNewObjList = (1u << 1) | (1u << 2); // 0x00000006
    public const uint TdsTypeString = 0x20;
    public const uint TdsTypeTimeStamp = 0x44;

    private static readonly DateTimeOffset LabViewEpochUtc = new(1904, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Regex Sha256HexRegex = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    public static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static void StampOperatorMetadataSegment(
        string tdmsFilePath,
        DateTimeOffset startUtc,
        DateTimeOffset stopUtc,
        string? testId = null,
        string? sdfSha256 = null,
        string groupName = "System")
    {
        if (string.IsNullOrWhiteSpace(tdmsFilePath))
        {
            throw new ArgumentException("TDMS file path is required.", nameof(tdmsFilePath));
        }
        if (string.IsNullOrWhiteSpace(groupName) || groupName.Contains('/') || groupName.Contains('\''))
        {
            throw new ArgumentException("Group name must be a simple unquoted TDMS group identifier.", nameof(groupName));
        }

        var utcStart = startUtc.ToUniversalTime();
        var utcStop = stopUtc.ToUniversalTime();
        if (utcStop < utcStart)
        {
            throw new ArgumentException("Operator.StopUtc must not precede Operator.StartUtc.", nameof(stopUtc));
        }

        if (sdfSha256 is not null && !Sha256HexRegex.IsMatch(sdfSha256))
        {
            throw new ArgumentException("VeriStand.SdfSha256 must be a lowercase 64-character hex SHA-256 digest.", nameof(sdfSha256));
        }

        var groupPath = $"/'{groupName}'";
        var props = new List<(string Name, uint DataType, byte[] ValueBytes)>
        {
            ("Operator.StartUtc", TdsTypeTimeStamp, EncodeTdmsTimestamp(utcStart)),
            ("Operator.StopUtc", TdsTypeTimeStamp, EncodeTdmsTimestamp(utcStop)),
        };

        if (!string.IsNullOrWhiteSpace(testId))
        {
            props.Add(("Operator.TestId", TdsTypeString, EncodeLengthPrefixedUtf8(testId.Trim())));
        }
        if (sdfSha256 is not null)
        {
            props.Add(("VeriStand.SdfSha256", TdsTypeString, EncodeLengthPrefixedUtf8(sdfSha256)));
        }

        byte[] metaBytes;
        using (var metaMs = new MemoryStream())
        using (var bw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((uint)1); // number of objects in segment
            WriteTdmsString(bw, groupPath);
            bw.Write(0xFFFFFFFFu); // raw data index = no raw data in this metadata segment
            bw.Write((uint)props.Count);
            foreach (var (pName, pType, pVal) in props)
            {
                WriteTdmsString(bw, pName);
                bw.Write(pType);
                bw.Write(pVal);
            }
            bw.Flush();
            metaBytes = metaMs.ToArray();
        }

        using var outFs = new FileStream(tdmsFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        outFs.Seek(0, SeekOrigin.End);
        using var segWriter = new BinaryWriter(outFs, Encoding.UTF8, leaveOpen: true);
        segWriter.Write(Encoding.ASCII.GetBytes("TDSm")); // 4-byte lead-in tag
        segWriter.Write(TocMetaDataAndNewObjList);        // 4-byte ToC mask (LE)
        segWriter.Write(TdmsVersion4713);                 // 4-byte version 4713
        segWriter.Write((ulong)metaBytes.LongLength);     // 8-byte next segment offset (metadata only, 0 raw bytes)
        segWriter.Write((ulong)metaBytes.LongLength);     // 8-byte raw data offset
        segWriter.Write(metaBytes);
        segWriter.Flush();
        outFs.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Reads back stamped Operator.* and VeriStand.SdfSha256 group properties across all TDMS v4713 segments.
    /// </summary>
    public static TdmsOperatorStampReadback ReadOperatorMetadata(string tdmsFilePath, string groupName = "System")
    {
        var targetGroupPath = $"/'{groupName}'";
        DateTimeOffset? startUtc = null;
        DateTimeOffset? stopUtc = null;
        string? testId = null;
        string? sdfSha = null;

        using var fs = File.OpenRead(tdmsFilePath);
        using var br = new BinaryReader(fs, Encoding.UTF8);

        while (fs.Position < fs.Length)
        {
            var segStart = fs.Position;
            var tag = br.ReadBytes(4);
            if (tag.Length != 4 || tag[0] != (byte)'T' || tag[1] != (byte)'D' || tag[2] != (byte)'S' || tag[3] != (byte)'m')
            {
                throw new InvalidDataException($"Invalid TDMS segment tag at byte offset {segStart}.");
            }

            uint toc = br.ReadUInt32();
            uint version = br.ReadUInt32();
            if (version != TdmsVersion4713 && version != 4712)
            {
                throw new InvalidDataException($"Unsupported TDMS version {version}.");
            }

            ulong nextSegOffset = br.ReadUInt64();
            ulong rawDataOffset = br.ReadUInt64();
            long bodyStart = fs.Position;

            if ((toc & (1u << 1)) != 0) // kTocMetaData
            {
                uint objCount = br.ReadUInt32();
                for (uint i = 0; i < objCount; i++)
                {
                    string objPath = ReadTdmsString(br);
                    uint rawIndex = br.ReadUInt32();
                    if (rawIndex != 0xFFFFFFFFu && rawIndex != 0x00000000u)
                    {
                        if (rawIndex == 0x69120000u || rawIndex == 0x69130000u)
                        {
                            throw new NotSupportedException("DAQmx raw data index not expected in metadata segment.");
                        }
                        // Skip standard raw data index header (datatype + arrayDim + numValues + optional totalSizeBytes)
                        uint dt = br.ReadUInt32();
                        _ = br.ReadUInt32(); // dimension
                        _ = br.ReadUInt64(); // count
                        if (dt == TdsTypeString)
                        {
                            _ = br.ReadUInt64(); // total string bytes
                        }
                    }

                    uint propCount = br.ReadUInt32();
                    for (uint p = 0; p < propCount; p++)
                    {
                        string pName = ReadTdmsString(br);
                        uint pType = br.ReadUInt32();
                        if (pType == TdsTypeTimeStamp)
                        {
                            ulong frac = br.ReadUInt64();
                            long secs = br.ReadInt64();
                            var ts = DecodeTdmsTimestamp(secs, frac);
                            if (objPath == targetGroupPath)
                            {
                                if (pName == "Operator.StartUtc") startUtc = ts;
                                else if (pName == "Operator.StopUtc") stopUtc = ts;
                            }
                        }
                        else if (pType == TdsTypeString)
                        {
                            string sVal = ReadTdmsString(br);
                            if (objPath == targetGroupPath)
                            {
                                if (pName == "Operator.TestId") testId = sVal;
                                else if (pName == "VeriStand.SdfSha256") sdfSha = sVal;
                            }
                        }
                        else
                        {
                            throw new NotSupportedException($"Unsupported TDMS property type 0x{pType:X} on '{pName}'.");
                        }
                    }
                }
            }

            fs.Position = checked(bodyStart + (long)nextSegOffset);
        }

        return new TdmsOperatorStampReadback(targetGroupPath, startUtc, stopUtc, testId, sdfSha);
    }

    /// <summary>
    /// Little-endian NI TDMS 0x44 timestamp: uint64 positive fractions (2^-64 s) followed by int64 seconds since 1904-01-01T00:00:00Z.
    /// </summary>
    public static byte[] EncodeTdmsTimestamp(DateTimeOffset utc)
    {
        var norm = utc.ToUniversalTime();
        long deltaTicks = norm.UtcTicks - LabViewEpochUtc.UtcTicks;
        long seconds = Math.DivRem(deltaTicks, TimeSpan.TicksPerSecond, out long remTicks);
        if (remTicks < 0)
        {
            seconds -= 1;
            remTicks += TimeSpan.TicksPerSecond;
        }

        // Convert remainder ticks (10^-7 s) into 2^-64 fractional seconds using 128-bit integer arithmetic
        UInt128 numerator = (UInt128)(ulong)remTicks << 64;
        ulong fractions = (ulong)(numerator / (ulong)TimeSpan.TicksPerSecond);

        var buf = new byte[16];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 8), fractions);
        BitConverter.TryWriteBytes(buf.AsSpan(8, 8), seconds);
        return buf;
    }

    public static DateTimeOffset DecodeTdmsTimestamp(long secondsSince1904, ulong fractions2Pow64)
    {
        UInt128 scaled = ((UInt128)fractions2Pow64 * (ulong)TimeSpan.TicksPerSecond + ((UInt128)1 << 63)) >> 64;
        long remTicks = (long)(ulong)scaled;
        return LabViewEpochUtc.AddSeconds(secondsSince1904).AddTicks(remTicks);
    }

    private static byte[] EncodeLengthPrefixedUtf8(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        var buf = new byte[4 + utf8.Length];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), (uint)utf8.Length);
        Buffer.BlockCopy(utf8, 0, buf, 4, utf8.Length);
        return buf;
    }

    private static void WriteTdmsString(BinaryWriter bw, string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        bw.Write((uint)utf8.Length);
        bw.Write(utf8);
    }

    private static string ReadTdmsString(BinaryReader br)
    {
        uint len = br.ReadUInt32();
        var bytes = br.ReadBytes(checked((int)len));
        return Encoding.UTF8.GetString(bytes);
    }
}
