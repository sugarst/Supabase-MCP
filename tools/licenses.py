"""List locked dependencies without contacting registries. Run after all solution restores."""
from pathlib import Path
import csv
import json
import sys
from xml.etree import ElementTree

root = Path(__file__).resolve().parents[1]
rows = set()
projects = ("src", "tests", "tools", "samples", "sdk")
for path in sorted(p for d in projects for p in (root / d).rglob("packages.lock.json")):
    assets = json.loads((path.parent / 'obj/project.assets.json').read_text(encoding='utf-8-sig'))
    for framework in json.loads(path.read_text(encoding='utf-8-sig'))['dependencies'].values():
        for name, info in framework.items():
            if info['type'].lower() == 'project' or name == 'GenericMcp.Core' or name.startswith('GenericMcp.Business.'):
                continue
            version = info['resolved']
            for folder in assets['packageFolders']:
                directory = Path(folder) / name.lower() / version.lower()
                spec = directory / (name.lower() + '.nuspec')
                if spec.exists():
                    break
            metadata = ElementTree.parse(spec).find('{*}metadata')
            declaration = metadata.find('{*}license')
            if declaration is None:
                license_id = metadata.findtext('{*}licenseUrl', 'UNKNOWN')
            else:
                license_id = declaration.text
                if declaration.get('type') == 'file':
                    license_id = 'file:' + license_id
            rows.add(('nuget', name, version, license_id))
for manifest in ('site/package-lock.json', 'tools/GenericMcp.Catalog/package-lock.json'):
    lock = json.loads((root / manifest).read_text(encoding='utf-8'))
    for key, entry in lock['packages'].items():
        if key:
            rows.add(('npm', key.split('node_modules/')[-1], entry['version'], entry.get('license','UNKNOWN')))
sys.stdout.reconfigure(encoding="utf-8", newline="")
writer = csv.writer(sys.stdout, lineterminator='\n')
writer.writerow(('ecosystem', 'name', 'version', 'declared_license'))
writer.writerows(sorted(rows))
