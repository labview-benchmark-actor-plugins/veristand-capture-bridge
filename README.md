# veristand-capture-bridge

Deterministic bridge plugin connecting **NI VeriStand** Stimulus Profile sequences and Embedded Data Logger TDMS captures to **LabVIEW Benchmark Actor** (`ADR-0107`), **mprr** (`v0.1.2` `mprr/operator-trigger@1`), **DIAdem Reviewer Station** (`ADR-0025`), and **wei04** (`VeriStandPclHealthChecker`).

## Components

- `VeriStand.CaptureBridge` (.NET library):
  - `OperatorTriggerStep`: Resolves `active-capture-pointer.json` fail-closed and appends `mprr/operator-trigger@1` JSONL milestones (`11` = `OPERATOR-START`, `12` = `OPERATOR-STOP`) to `<runDir>/operator-triggers.jsonl`.
  - `TdmsOperatorGroupStamper`: Appends a standard NI TDMS `v4713` metadata segment (`0x44` `tdsTypeTimeStamp` + `0x20` `tdsTypeString`) stamping `Operator.StartUtc`, `Operator.StopUtc`, `Operator.TestId`, and `VeriStand.SdfSha256` onto the VeriStand `/System` TDMS group.
- `tools/lint_nivssdf.py`: Fail-closed static linter for `.nivssdf` System Definition XML files.
