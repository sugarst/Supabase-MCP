"""Inspect staged files or all reachable objects. Never emit matched values."""
import argparse
import collections
from pathlib import Path
import re
import subprocess

RULES = {
    'key': rb'-----BEGIN (?:OPENSSH |EC |RSA |DSA |ENCRYPTED )?PRIVATE KEY-----',
    'jwt': rb'eyJ[\w-]{8,}\.[\w-]{8,}\.[\w-]{8,}',
    'token': rb'(?:gh[porsu]_|github_pat_|sb_secret_|xox[baprs]-)[\w-]{15,}',
    'uri': rb'(?:postgres(?:ql)?|https?)://[^\s/:]+:[^@\s]{4,}@',
    'credential': rb"""(?:password|anon[_-]?key|api[_-]?key|secret|token)\s*["']?\s*[:=]\s*["']?[a-z0-9_+/=-]{20,}""",
    'kube': rb'(?:client-key-data|client-certificate-data|certificate-authority-data):\s*\S{20,}',
    'domain': rb'(?<![\w.])[\w.-]+\.(?:lan|corp|internal)\b',
    'ip': rb'(?<![\d.])(?:10\.\d{1,3}|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d{1,3}\.\d{1,3}(?![\d.])',
    'path': rb'[a-z]:[\\/](?:Users|CodeRepos)[\\/]',
    'email': rb'[\w.+-]+@[\w.-]+\.[a-z]{2,}',
}


def git(*args):
    return subprocess.check_output(['git', *args])


def objects(history):
    if not history:
        for record in git('ls-files', '--stage', '-z').split(b'\0'):
            if record:
                meta, path = record.split(b'\t', 1)
                yield meta.split()[1], path
        return
    if git('rev-parse', '--is-shallow-repository').strip() != b'false':
        raise SystemExit('Fetch full history before review.')
    for record in git('rev-list', '--all', '--objects').splitlines():
        oid, _, path = record.partition(b' ')
        yield oid, path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--history', action='store_true')
    parser.add_argument('--locations', action='store_true', help='show object IDs and line numbers locally')
    parser.add_argument('--pattern-file', type=Path, help='private literal markers, one per line')
    args = parser.parse_args()
    patterns = {k: re.compile(v, re.I) for k, v in RULES.items()}
    if args.pattern_file:
        words = [re.escape(x.strip()) for x in args.pattern_file.read_bytes().splitlines() if x.strip()]
        if words:
            patterns['site'] = re.compile(b'|'.join(words), re.I)
    counts, kinds = collections.Counter(), collections.Counter()
    with subprocess.Popen(['git', 'cat-file', '--batch'], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc:
        for oid, path in objects(args.history):
            proc.stdin.write(oid + b'\n')
            proc.stdin.flush()
            _, kind, size = proc.stdout.readline().split()
            data = proc.stdout.read(int(size))
            if proc.stdout.read(1) != b'\n':
                raise ValueError('Incomplete Git object')
            kinds[kind.decode()] += 1
            if kind == b'tree':
                continue
            if kind == b'commit':
                data = data.partition(b'\n\n')[2]  # review author metadata separately
            data += b'\n' + path
            for name, pattern in patterns.items():
                match = pattern.search(data)
                if match:
                    counts[name] += 1
                    if args.locations:
                        print(name, oid[:12].decode(), data.count(b'\n', 0, match.start()) + 1)
        proc.stdin.close()
    if proc.returncode:
        raise SystemExit(proc.returncode)
    print('objects', dict(kinds), 'review', dict(counts))
    raise SystemExit(1 if counts else 0)


if __name__ == '__main__':
    main()
