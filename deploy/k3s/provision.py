"""Bootstrap the unified runtime against the original example database after 005."""
import argparse
import base64
import json
from pathlib import Path
import re
import secrets
import subprocess

HERE = Path(__file__).resolve().parent
SECRET = "generic-mcp-data"
SUFFIX = ("@supabase-db.supabase.svc.cluster.local:5432/postgres"
          "?sslmode=verify-full&sslrootcert=/etc/generic-mcp/ca/example-ca.crt")


def run(*args, body=None, sensitive=False):
    result = subprocess.run(["kubectl", "--kubeconfig", options.kubeconfig, "-n", "supabase", *args],
                            input=body, capture_output=True, encoding="utf-8", timeout=90)
    if result.returncode:
        if sensitive:
            raise RuntimeError("Provisioning failed. Verify prerequisites, Secret and database state.")
        raise RuntimeError(result.stderr[:400])
    return result.stdout.strip()


def create_secret():
    if run("get", "secret", SECRET, "--ignore-not-found", "-o", "name"):
        raise RuntimeError("Runtime secret already exists, refusing rotation")
    uri = "postgresql://mcp_gateway:" + secrets.token_urlsafe(36) + SUFFIX
    resource = {"apiVersion": "v1", "kind": "Secret", "metadata": {"name": SECRET},
                "stringData": {"postgrest": uri, "confirmation": secrets.token_urlsafe(48)}}
    run("create", "-f", "-", body=json.dumps(resource), sensitive=True)


def expand_sql(match):
    # Keep each migration's PL/pgSQL bodies intact, removing only its outer transaction.
    text = (HERE / match[1]).read_text(encoding="utf-8")
    text, count = re.subn(r"^(?:begin|commit);[ \t]*$", "", text, flags=re.MULTILINE)
    if count != 2:
        raise ValueError("Unexpected migration transaction boundaries")
    return text


def migrate():
    value = run("get", "secret", SECRET, "-o", "jsonpath={.data.postgrest}", sensitive=True)
    uri = base64.b64decode(value, validate=True).decode()
    match = re.fullmatch(r"postgresql://mcp_gateway:([A-Za-z0-9_-]{48})" + re.escape(SUFFIX), uri)
    if not match:
        raise ValueError("Unexpected runtime database URI")
    script = (HERE / "unified.sql").read_text(encoding="utf-8")
    script = re.sub(r"^\\ir (.+)$", expand_sql, script, flags=re.MULTILINE)
    execute("\\set mcp_gateway_password " + match[1] + "\n" + script, sensitive=True)


def execute(script, sensitive=False):
    run("exec", "-i", "supabase-db-0", "-c", "db", "--", "psql", "-XAtq",
        "-v", "ON_ERROR_STOP=1", "-U", "supabase_admin", "postgres", body=script, sensitive=sensitive)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--kubeconfig", required=True)
    parser.add_argument("operation", choices=["secret", "database", "storage"])
    options = parser.parse_args()
    if options.operation == "secret":
        create_secret()
    elif options.operation == "database":
        migrate()
    else:
        execute((HERE / "storage.sql").read_text(encoding="utf-8"))
    print(options.operation, "complete")
