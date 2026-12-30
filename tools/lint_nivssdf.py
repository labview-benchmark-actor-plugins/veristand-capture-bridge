#!/usr/bin/env python3
"""Fail-closed static portability & real-time loop linter for NI VeriStand (.nivssdf) files."""
from __future__ import annotations

import argparse
from pathlib import Path, PurePosixPath
import re
import sys
import xml.etree.ElementTree as ET

PRIVATE_WIN_USER_RE = re.compile(r"^[A-Za-z]:/Users/(?!Public(?:/|$))([^/]+)/", re.IGNORECASE)
PRIVATE_LINUX_HOME_RE = re.compile(r"^/home/(?!lvuser(?:/|$)|admin(?:/|$))([^/]+)/")


def _strip_ns(tag: str) -> str:
    return tag.rsplit("}", 1)[-1] if "}" in tag else tag


def _norm_path(raw: str) -> str:
    return raw.strip().strip('"').strip("'").replace("\\", "/")


def lint_nivssdf_file(sdf_path: Path, repo_root: Path | None = None) -> list[str]:
    findings: list[str] = []
    if not sdf_path.is_file():
        return [f"{sdf_path}: file does not exist"]

    raw_text = sdf_path.read_text(encoding="utf-8", errors="replace").lstrip("\ufeff \t\r\n")
    try:
        root = ET.fromstring(raw_text)
    except ET.ParseError as exc:
        return [f"{sdf_path}: malformed XML ({exc})"]

    saw_pcl_rate = False
    path_candidates: list[str] = []

    for elem in root.iter():
        t_low = _strip_ns(elem.tag).lower()
        for ak, av in elem.attrib.items():
            ak_low = _strip_ns(ak).lower()
            av_s = (av or "").strip()
            if not av_s:
                continue
            if ak_low in ("controllooprate", "targetrate", "looprate", "ratehz"):
                saw_pcl_rate = True
                try:
                    rate = float(av_s)
                    if rate <= 0.0:
                        findings.append(f"{sdf_path}: non-positive PCL loop rate '{av_s}'")
                except ValueError:
                    findings.append(f"{sdf_path}: non-numeric PCL loop rate '{av_s}'")
            elif "path" in ak_low or ak_low in ("bitfile", "dependentfile", "modelpath"):
                path_candidates.append(av_s)

        body = (elem.text or "").strip()
        if body:
            if t_low in ("controllooprate", "targetrate"):
                saw_pcl_rate = True
                try:
                    rate = float(body)
                    if rate <= 0.0:
                        findings.append(f"{sdf_path}: non-positive PCL loop rate '{body}'")
                except ValueError:
                    findings.append(f"{sdf_path}: non-numeric PCL loop rate '{body}'")
            elif "path" in t_low or t_low in ("bitfile", "bitfilepath", "dependentfile", "filepath"):
                path_candidates.append(body)

    if not saw_pcl_rate:
        findings.append(f"{sdf_path}: missing explicit Primary Control Loop rate (ControlLoopRate / TargetRate)")

    eff_root = (repo_root or sdf_path.parent).resolve()
    for raw_ref in path_candidates:
        norm = _norm_path(raw_ref)
        if not norm:
            continue
        m_win = PRIVATE_WIN_USER_RE.match(norm)
        if m_win:
            findings.append(f"{sdf_path}: non-portable developer Windows profile path '{raw_ref}' (user '{m_win.group(1)}')")
            continue
        m_lin = PRIVATE_LINUX_HOME_RE.match(norm)
        if m_lin:
            findings.append(f"{sdf_path}: non-portable developer Linux home path '{raw_ref}' (user '{m_lin.group(1)}')")
            continue

        is_abs = bool(re.match(r"^[A-Za-z]:/", norm)) or norm.startswith("/")
        ext = PurePosixPath(norm).suffix.lower()
        if not is_abs and ext in (".lvbitx", ".lvlibp", ".lvmodel", ".dll", ".so", ".fmu"):
            rel_file = (sdf_path.parent / norm).resolve()
            try:
                rel_file.relative_to(eff_root)
            except ValueError:
                findings.append(f"{sdf_path}: relative artifact '{raw_ref}' escapes repository root '{eff_root}'")
                continue
            if not rel_file.is_file():
                findings.append(f"{sdf_path}: missing repo-relative VeriStand artifact '{raw_ref}'")

    return findings


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Fail-closed static linter for NI VeriStand .nivssdf files.")
    ap.add_argument("paths", nargs="+", help=".nivssdf files or directories to scan")
    ap.add_argument("--repo-root", type=Path, default=None, help="Repository root boundary for relative artifacts")
    args = ap.parse_args(argv)

    sdf_files: list[Path] = []
    for raw_p in args.paths:
        p = Path(raw_p)
        if p.is_dir():
            sdf_files.extend(sorted(p.rglob("*.nivssdf")))
        else:
            sdf_files.append(p)

    if not sdf_files:
        print("FAIL: no .nivssdf files matched", file=sys.stderr)
        return 1

    all_findings: list[str] = []
    for sdf in sdf_files:
        all_findings.extend(lint_nivssdf_file(sdf, args.repo_root))

    if all_findings:
        for f in all_findings:
            print(f"FAIL: {f}", file=sys.stderr)
        return 1

    print(f"PASS: {len(sdf_files)} .nivssdf file(s) passed portability and PCL rate checks")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
