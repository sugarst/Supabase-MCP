"""Keep sample contracts and write RPCs out of the shared runtime and fresh install."""
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SAMPLE = re.compile(
    r"""['"]order['"]|orders\b|\border_|_order\b|_order_|check_order|"""
    r"AtomicOrderWrites|OrderIngressKey|OrderReceipt|OrderWriteAdapter|OrderMcp|订单",
    re.IGNORECASE,
)


class PlatformBoundaryTests(unittest.TestCase):
    def check_source(self, path):
        source = path.read_text(encoding="utf-8")
        # These two expressions parse the sort clause in the constrained SELECT grammar.
        source = source.replace('Take("order")', '').replace("p_spec->'order'", '')
        self.assertIsNone(SAMPLE.search(source))

    def test_shared_sources_and_templates_do_not_bind_the_sample(self):
        files = [
            ROOT / "tools/GenericMcp.Catalog/business.mjs",
            ROOT / "tools/GenericMcp.Catalog/release.mjs",
            ROOT / "tools/GenericMcp.Catalog/delivery.mjs",
            ROOT / "tools/GenericMcp.Catalog/implementation.mjs",
            ROOT / "tools/business_release.py",
            ROOT / "tools/GenericMcp.Catalog/rehearse.mjs",
            ROOT / "tools/workbuddy/relay.mjs",
            ROOT / "tools/workbuddy/Start-WorkBuddy.ps1",
        ]
        for tool in ("business.mjs", "delivery.mjs", "rehearse.mjs"):
            text = (ROOT / "tools/GenericMcp.Catalog" / tool).read_text(encoding="utf-8")
            self.assertNotRegex(text, r"stock_items|inventory\.(read|export)|stock-items\.example")
        for folder in ("src", "tools/GenericMcp.Generator", "deploy/k3s/business"):
            files.extend(p for p in (ROOT / folder).rglob("*")
                         if p.suffix in {".cs", ".yaml", ".conf", ".json"}
                         and not {"obj", "bin"}.intersection(p.parts) and p.name != "packages.lock.json")
        for path in files:
            with self.subTest(path=str(path.relative_to(ROOT))):
                self.check_source(path)

    def test_fresh_install_has_no_business_seeds_or_legacy_steps(self):
        script = ROOT / "docs/migrations/platform/install.sql"
        includes = re.findall(r"^\\ir (\S+)", script.read_text(encoding="utf-8"), re.M)
        self.assertEqual(includes[-6:], ["../022_platform_upgrade.sql", "../023_catalog_governance.sql",
                                          "../024_identity_guard.sql", "../025_personal_tokens.sql", "../026_portal_sessions.sql",
                                          "../027_delegation_reservations.sql"])
        for name in includes:
            with self.subTest(sql=name):
                path = (script.parent / name).resolve()
                self.assertTrue(path.is_relative_to(ROOT / "docs/migrations"))
                self.check_source(path)
