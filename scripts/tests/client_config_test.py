"""Run with Python 3.11+ (or tomli) on Windows. All client paths point to fixtures."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

try:
    import tomllib
except ImportError:
    import tomli as tomllib

SCRIPTS = Path(__file__).resolve().parents[1]
FIXTURE = """
model = "sample"
[mcp_servers.revit-2027]
command = "custom"
args = ["one"]
[mcp_servers.revit-2027.env]
REVIT_MCP_PROFILE = "inspection"
[mcp_servers.other]
command = "other"
[mcp_servers."revit-2027".tools."some.tool"] # keep unless forced
approval_mode = "approve"
[mcp_servers.revit-2025]
command = "legacy"
[mcp_servers.revit-2025.env]
EXTRA = "unchanged"
[projects.'C:\\Demo']
trust_level = "trusted"
"""


class ClientConfig(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="revit-client-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        for script in ["install.ps1", "uninstall.ps1", "client-config.ps1"]:
            shutil.copyfile(SCRIPTS / script, self.root / script)
        for name in ["RevitMCPAddin.dll", "RevitMCP.Core.dll", "RevitMCPAddin.addin"]:
            (self.root / name).touch()
        (self.root / "mcp-server/dist").mkdir(parents=True)
        (self.root / "mcp-server/dist/index.js").touch()
        self.toml = self.root / ".codex/config.toml"
        self.toml.parent.mkdir()
        self.toml.write_text(FIXTURE, encoding="utf8")
        self.clients = [self.root / f for f in [
            "Claude/claude_desktop_config.json", ".cursor/mcp.json", ".gemini/settings.json"]]
        self.original = {"other": [["one"]], "mcpServers": {
            "other": {"args": ["one"]}, "revit-2025": {"command": "legacy"},
            "revit-2027": {"env": {"REVIT_MCP_PROFILE": "inspection"}}}}
        for path in self.clients:
            path.parent.mkdir()
            path.write_text(json.dumps(self.original), encoding="utf8")

    def run_script(self, action, year, force=False):
        # Set the paths inside the child after shell startup, even if Windows resets USERPROFILE.
        command = """
        $ErrorActionPreference = 'Stop'
        $root = (Get-Location).Path
        if ($root -ne $env:FIXTURE_ROOT) { throw 'Incorrect test directory' }
        $env:APPDATA = $env:LOCALAPPDATA = $env:USERPROFILE = $root
        $opts = @{Client=@('codex','claude','gemini','cursor'); ServerInstallDir="$root/bridge đ"}
        """
        if action == "install":
            command += "$opts.SkipNpm=$true\n"
        if force:
            command += "$opts.ForceClientConfig=$true\n"
        command += f"& ./{action}.ps1 @opts -RevitVersions {year}"
        proc = subprocess.run([os.getenv("TEST_SHELL", "powershell.exe"), "-NoProfile",
                               "-ExecutionPolicy", "Bypass", "-Command", command],
                              cwd=self.root, env=dict(os.environ, FIXTURE_ROOT=str(self.root)),
                              capture_output=True)
        self.assertEqual(proc.returncode, 0, proc.stderr)
        data = tomllib.loads(self.toml.read_text(encoding="utf-8-sig"))
        self.assertEqual(data["projects"], tomllib.loads(FIXTURE)["projects"])
        servers = data["mcp_servers"]
        for k in ("other", "revit-2025"):
            self.assertEqual(servers[k], tomllib.loads(FIXTURE)["mcp_servers"][k])
        for path in self.clients:
            config = json.loads(path.read_text(encoding="utf-8-sig"))
            self.assertEqual(config["other"], self.original["other"])
            for k in ("other", "revit-2025"):
                self.assertEqual(config["mcpServers"][k], self.original["mcpServers"][k])
            for k in ("revit-2026", "revit-2027"):
                self.assertEqual(k in config["mcpServers"], k in servers)
                if k in servers:
                    self.assertEqual(config["mcpServers"][k]["env"], servers[k]["env"])
                    if servers[k]["command"] == "node":
                        self.assertEqual(config["mcpServers"][k]["args"], servers[k]["args"])
        return servers

    def test_reinstall_force_and_remove(self):
        before = [p.read_bytes() for p in [self.toml, *self.clients]]
        self.run_script("install", 2027)
        self.assertEqual(before, [p.read_bytes() for p in [self.toml, *self.clients]])
        servers = self.run_script("install", 2026)
        self.assertEqual(servers["revit-2027"], tomllib.loads(FIXTURE)["mcp_servers"]["revit-2027"])
        self.assertEqual(servers["revit-2026"]["tool_timeout_sec"], 960)
        self.assertIn("bridge đ", servers["revit-2026"]["args"][0])
        self.assertEqual(servers, self.run_script("install", 2026))
        replaced = self.run_script("install", 2027, True)
        self.assertNotIn("tools", replaced["revit-2027"])
        self.assertEqual(replaced["revit-2027"]["env"]["REVIT_MCP_PORT"], "7892")
        removed = self.run_script("uninstall", 2027)
        self.assertNotIn("revit-2027", removed)
        self.assertEqual(servers["revit-2026"], removed["revit-2026"])
        self.assertTrue((self.root / "bridge đ/dist/index.js").is_file())

    def test_remove_with_child_tables(self):
        self.assertNotIn("revit-2027", self.run_script("uninstall", 2027))


if __name__ == "__main__":
    unittest.main()
