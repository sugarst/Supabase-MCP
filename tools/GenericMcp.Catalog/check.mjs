import {mkdirSync, writeFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {loadSources, output} from './sources.mjs';
import {compile, differences, writeCandidate} from './release.mjs';
import {digest, verify} from './verify.mjs';

const report = {status: 'failed', differences: []};
try {
  const sources = loadSources(process.argv[2] === '--write-candidate');
  report.profile = sources.registry.profile;
  report.sha256 = digest(sources.registry);
  report.differences = verify(sources);
  if (!report.differences.length) {
    const files = compile(sources);
    if (process.argv[2] === '--write-candidate') writeCandidate(files);
    report.differences = differences(files);
    report.candidate = JSON.parse(files['manifest.json']);
  }
  if (!report.differences.length) {
    report.status = 'passed';
    report.tools = sources.registry.tools.map(t => t.service + '__' + t.sdk.name).sort();
    report.rejectedArguments = sources.registry.tools.reduce((n,t) => n + t.rejectedArguments.length, 0);
    console.log(report.profile, report.tools.length, 'tools, no differences. SHA-256', report.sha256);
  }
} catch (e) {
  report.differences = [e.message];
}
if (report.status !== 'passed') {
  console.error(report.differences.join('\n'));
  process.exitCode = 1;
}
mkdirSync(output, {recursive: true});
writeFileSync(resolve(output, 'report.json'), JSON.stringify(report, null, 2) + '\n');
