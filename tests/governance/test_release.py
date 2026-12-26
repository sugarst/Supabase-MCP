"""Offline checks only. Never upload an image or invoke a cluster client."""
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from xml.etree import ElementTree

from deploy.docs import release


class ReleaseTests(unittest.TestCase):
    def test_targets_require_https_and_no_url_injection(self):
        self.assertEqual(release.target_host("https://docs.example.invalid:8443"), "docs.example.invalid")
        for value in ("http://localhost", "https://a:b@host", "https://a/extra",
                      "https://a\nkey: value", "https://a:0", "https://a:70000", "https://a?x"):
            with self.subTest(value=value), self.assertRaises(ValueError):
                release.target_host(value)

    def test_render_only_validated_targets(self):
        with patch.object(release, 'ORIGIN', 'https://docs.example.invalid:8443'), \
                patch.object(release, 'REGISTRY', 'registry.example.invalid:5000'):
            digest = 'sha256:' + 'a' * 64
            rendered = release.render(digest).decode()
            self.assertIn('hostnames: [docs.example.invalid]', rendered)
            self.assertIn('registry.example.invalid:5000/infra/generic-mcp-docs@' + digest, rendered)
            self.assertNotIn('IMAGE_DIGEST', rendered)
            with self.assertRaises(ValueError):
                release.render('latest')

    def test_target_change_blocks_publish_before_any_external_action(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(release, 'OUTPUT', Path(tmp)), \
                patch.object(release, 'EXPECTED', 'https://new.example.invalid'), \
                patch.object(sys, 'argv', ['release', 'publish', 'old']), \
                patch.object(release, 'run') as run, patch.object(release, 'upload') as upload:
            (Path(tmp) / 'target.json').write_text(json.dumps([release.ORIGIN, release.REGISTRY, '']))
            with self.assertRaisesRegex(SystemExit, 'Target changed'):
                release.main()
            run.assert_not_called()
            upload.assert_not_called()

    def test_phase2_readonly_upgrade_is_shipped_in_order(self):
        root = release.ROOT
        guide = (root / "docs/第二阶段增强-k3s隔离验证与交付.md").read_text(encoding="utf-8")
        lab = (root / "tests/k3s/lab.py").read_text(encoding="utf-8")
        # A clean checkout must include the actual SQL and both upgrade paths.
        for migration in ("012_identity_bindings", "013_delegation_sessions", "014_delegation_grants",
                          "015_delegation_lifecycle", "017_binding_recovery", "018_workload_audit",
                          "020_identity_upgrade", "021_workload_tools", "022_platform_upgrade", "023_catalog_governance",
                          "024_identity_guard", "025_personal_tokens", "026_portal_sessions", "027_delegation_reservations"):
            path = f"migrations/{migration}.sql"
            self.assertTrue((root / "docs" / path).is_file(), path)
            link = f"]({path})"
            self.assertIn(link, guide)
            guide = guide.split(link, 1)[1]
            self.assertIn(f'"{migration}"', lab)
            lab = lab.split(f'"{migration}"', 1)[1]

    def test_license_and_core_version(self):
        root = release.ROOT
        digest = hashlib.sha256((root / 'LICENSE').read_bytes().replace(b'\r\n', b'\n')).hexdigest()
        self.assertEqual(digest, 'cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30')
        props = ElementTree.parse(root / 'Directory.Build.props')
        self.assertEqual(props.findtext('.//PackageLicenseExpression'), 'Apache-2.0')
        core = ElementTree.parse(root / 'src/GenericMcp.Core/GenericMcp.Core.csproj')
        version = core.findtext('.//Version')
        packages = ElementTree.parse(root / 'samples/OrderMcp/Directory.Packages.props')
        self.assertEqual(version, packages.find(".//PackageVersion[@Include='GenericMcp.Core']").get('Version'))
        self.assertNotEqual(version, '0.3.0')
