from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest

TOOLS_DIR = Path(__file__).resolve().parents[2] / "tools"
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import lint_nivssdf as ln  # noqa: E402


class LintNivssdfTests(unittest.TestCase):
    def test_accepts_public_custom_device_rt_target_and_existing_relative_lvbitx(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "fpga").mkdir()
            (root / "fpga" / "Chassis.lvbitx").write_bytes(b"<Bitfile/>")
            sdf = root / "Bench.nivssdf"
            sdf.write_text(
                """<SystemDefinition Version="2026.0">
  <Target Name="RT" OperatingSystem="NI Linux Real-Time" ControlLoopRate="1000">
    <CustomDevice Path="C:\\Users\\Public\\Documents\\National Instruments\\NI VeriStand 2026\\Custom Devices\\Engine.lvlibp" />
    <Model Path="/home/lvuser/natinst/VeriStand/Models/plant.so" />
    <FPGA BitfilePath="fpga\\Chassis.lvbitx" />
  </Target>
</SystemDefinition>""",
                encoding="utf-8",
            )
            self.assertEqual(ln.lint_nivssdf_file(sdf, root), [])

    def test_rejects_private_developer_profile_zero_pcl_rate_and_missing_lvbitx(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            sdf = root / "Broken.nivssdf"
            sdf.write_text(
                """<SystemDefinition Version="2026.0">
  <Target Name="RT" ControlLoopRate="0">
    <CustomDevice Path="C:\\Users\\AliceDev\\Desktop\\MyCustom.lvlibp" />
    <FPGA BitfilePath="fpga\\Missing.lvbitx" />
  </Target>
</SystemDefinition>""",
                encoding="utf-8",
            )
            findings = ln.lint_nivssdf_file(sdf, root)
            self.assertEqual(len(findings), 3)
            self.assertTrue(any("non-positive PCL loop rate" in f for f in findings))
            self.assertTrue(any("AliceDev" in f for f in findings))
            self.assertTrue(any("Missing.lvbitx" in f for f in findings))


if __name__ == "__main__":
    unittest.main()
