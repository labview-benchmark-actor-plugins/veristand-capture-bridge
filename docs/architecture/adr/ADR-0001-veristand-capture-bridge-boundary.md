# ADR-0001: NI VeriStand Operator-Trigger & TDMS Group Stamping Bridge Boundary

- **Status:** Accepted
- **Date:** 2026-12-30

## Context

NI VeriStand Stimulus Profile sequences orchestrate real-time SUT measurement windows while LabVIEW Benchmark Actor (`ADR-0107`) records visual/PDH capture rings, DIAdem Reviewer Station (`ADR-0025`) anchors initial review cursors, and `wei04` (`VeriStandPclHealthChecker`) verifies zero `HP Count` delta across `[Operator.StartUtc, Operator.StopUtc]`.

## Decision

1. `OperatorTriggerStep` emits `mprr/operator-trigger@1` JSONL records using workload milestones `11` (`OPERATOR-START`) and `12` (`OPERATOR-STOP`), above pinned boot IDs `1..4` and RFB transport IDs `5..10`.
2. `TdmsOperatorGroupStamper` appends a non-destructive TDMS `v4713` metadata lead-in segment stamping `Operator.StartUtc` (`0x44`), `Operator.StopUtc` (`0x44`), `Operator.TestId` (`0x20`), and lowercase 64-hex `VeriStand.SdfSha256` (`0x20`) onto `/System`.
3. `tools/lint_nivssdf.py` enforces clean-tree portability (rejecting developer-private `C:\Users\<user>` paths, non-positive PCL loop rates, and missing repo-relative `.lvbitx` bitfiles).
