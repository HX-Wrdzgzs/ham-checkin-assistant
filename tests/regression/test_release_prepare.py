"""Release 产物生成回归测试：真实 hash 驱动清单，不访问 GitHub。"""
from __future__ import annotations

import hashlib
import json
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from release import (
    CHECKSUM_ASSET_NAME,
    GITHUB_LEGACY_UPLOAD_ASSET_NAME,
    LEGACY_RELEASE_ASSET_NAME,
    RELEASE_ASSET_NAME,
    _changelog_notes,
    prepare_release,
)


class TestReleasePrepare(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="ham_release_"))

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_prepare_release_uses_actual_exe_sha256(self):
        exe = self.tmp / "dist" / "HAM点名助手.exe"
        exe.parent.mkdir()
        exe.write_bytes(b"real-built-exe-bytes")
        release_dir = self.tmp / "release"
        manifest_path = self.tmp / "updates" / "latest.json"

        manifest = prepare_release(
            exe,
            version="1.2.3",
            tag_name="v1.2.3",
            release_dir=release_dir,
            manifest_path=manifest_path,
        )
        digest = hashlib.sha256(exe.read_bytes()).hexdigest()
        self.assertEqual((release_dir / RELEASE_ASSET_NAME).read_bytes(), exe.read_bytes())
        self.assertEqual(
            (release_dir / LEGACY_RELEASE_ASSET_NAME).read_bytes(), exe.read_bytes())
        self.assertEqual(
            (release_dir / GITHUB_LEGACY_UPLOAD_ASSET_NAME).read_bytes(), exe.read_bytes())
        self.assertEqual(
            (release_dir / CHECKSUM_ASSET_NAME).read_text(encoding="utf-8"),
            f"{digest}  {RELEASE_ASSET_NAME}\n"
            f"{digest}  {LEGACY_RELEASE_ASSET_NAME}\n",
        )
        saved = json.loads(manifest_path.read_text(encoding="utf-8"))
        self.assertEqual(saved, manifest)
        self.assertEqual(saved["sha256"], digest)
        self.assertTrue(saved["download_url"].endswith("/v1.2.3/HAM.exe"))

    def test_prepare_release_overwrites_stale_same_size_same_mtime_asset(self):
        exe = self.tmp / "dist" / "HAM点名助手.exe"
        exe.parent.mkdir()
        exe.write_bytes(b"new-build")
        release_dir = self.tmp / "release"
        release_dir.mkdir()
        release_exe = release_dir / RELEASE_ASSET_NAME
        release_exe.write_bytes(b"old-build")
        shutil.copystat(exe, release_exe)

        prepare_release(
            exe,
            version="1.2.3",
            tag_name="v1.2.3",
            release_dir=release_dir,
            manifest_path=self.tmp / "latest.json",
        )

        self.assertEqual(release_exe.read_bytes(), b"new-build")
        self.assertEqual(
            (release_dir / LEGACY_RELEASE_ASSET_NAME).read_bytes(), b"new-build")
        self.assertEqual(
            (release_dir / GITHUB_LEGACY_UPLOAD_ASSET_NAME).read_bytes(), b"new-build")

    def test_prepare_release_rejects_tag_version_mismatch(self):
        exe = self.tmp / "HAM点名助手.exe"
        exe.write_bytes(b"exe")
        with self.assertRaisesRegex(ValueError, "Tag.*不一致"):
            prepare_release(
                exe,
                version="1.2.3",
                tag_name="v1.2.4",
                release_dir=self.tmp / "release",
                manifest_path=self.tmp / "latest.json",
            )

    def test_prepare_release_accepts_explicit_test_tag(self):
        exe = self.tmp / "HAM.exe"
        exe.write_bytes(b"test-release-exe")
        manifest = prepare_release(
            exe,
            version="0.0.2",
            tag_name="HX-HAM-0.0.2",
            release_dir=self.tmp / "release",
            manifest_path=self.tmp / "latest.json",
        )
        self.assertEqual(manifest["tag_name"], "HX-HAM-0.0.2")
        self.assertIn("/HX-HAM-0.0.2/HAM.exe", manifest["download_url"])

    def test_prepare_release_rejects_missing_exe_without_touching_manifest(self):
        manifest = self.tmp / "latest.json"
        manifest.write_text('{"version":"old"}\n', encoding="utf-8")
        with self.assertRaises(FileNotFoundError):
            prepare_release(
                self.tmp / "missing.exe",
                version="1.2.3",
                release_dir=self.tmp / "release",
                manifest_path=manifest,
            )
        self.assertEqual(manifest.read_text(encoding="utf-8"), '{"version":"old"}\n')

    def test_changelog_notes_prefers_release_notes_file(self):
        notes_dir = self.tmp / "release-notes"
        notes_dir.mkdir()
        (notes_dir / "v9.9.9.md").write_text(
            "\n# 发布公告 v9.9.9\n\n- 新功能\n\n", encoding="utf-8")
        changelog = self.tmp / "CHANGELOG.md"
        changelog.write_text(
            "# 变更日志\n\n## 9.9.9 (2026-01-01)\n\n- 旧日志\n", encoding="utf-8")

        notes = _changelog_notes("9.9.9", changelog, notes_dir)

        self.assertEqual(notes, "# 发布公告 v9.9.9\n\n- 新功能")

    def test_changelog_notes_falls_back_to_changelog_section(self):
        changelog = self.tmp / "CHANGELOG.md"
        changelog.write_text(
            "# 变更日志\n\n## 9.9.9 (2026-01-01)\n\n- 修复 A\n- 修复 B\n\n"
            "## 9.9.8\n\n- 更早\n",
            encoding="utf-8",
        )

        notes = _changelog_notes("9.9.9", changelog, self.tmp / "release-notes")

        # 沿用既有 CHANGELOG 解析行为：标题行版本号之后的日期后缀保留在正文里。
        self.assertEqual(notes, "(2026-01-01)\n\n- 修复 A\n- 修复 B")

    def test_changelog_notes_returns_empty_when_missing_everywhere(self):
        changelog = self.tmp / "CHANGELOG.md"
        changelog.write_text(
            "# 变更日志\n\n## 未发布\n\n- 待发布\n", encoding="utf-8")

        notes = _changelog_notes("9.9.9", changelog, self.tmp / "release-notes")

        self.assertEqual(notes, "")

    def test_changelog_notes_ignores_blank_release_notes_file(self):
        notes_dir = self.tmp / "release-notes"
        notes_dir.mkdir()
        (notes_dir / "v9.9.9.md").write_text("  \n\t\n", encoding="utf-8")
        changelog = self.tmp / "CHANGELOG.md"
        changelog.write_text(
            "# 变更日志\n\n## 9.9.9 (2026-01-01)\n\n- 修复 A\n- 修复 B\n",
            encoding="utf-8",
        )

        notes = _changelog_notes("9.9.9", changelog, notes_dir)

        self.assertEqual(notes, "(2026-01-01)\n\n- 修复 A\n- 修复 B")

    def test_prepare_release_writes_release_notes_only_when_present(self):
        exe = self.tmp / "HAM.exe"
        exe.write_bytes(b"exe-bytes")
        manifest_path = self.tmp / "latest.json"
        release_dir = self.tmp / "release"

        with patch("release._changelog_notes", return_value="说明文本"):
            manifest = prepare_release(
                exe, version="1.2.3",
                release_dir=release_dir, manifest_path=manifest_path)
        saved = json.loads(manifest_path.read_text(encoding="utf-8"))
        self.assertEqual(manifest["release_notes"], "说明文本")
        self.assertEqual(saved["release_notes"], "说明文本")

        with patch("release._changelog_notes", return_value=""):
            manifest = prepare_release(
                exe, version="1.2.3",
                release_dir=release_dir, manifest_path=manifest_path)
        saved = json.loads(manifest_path.read_text(encoding="utf-8"))
        self.assertNotIn("release_notes", manifest)
        self.assertNotIn("release_notes", saved)


if __name__ == "__main__":
    unittest.main()
