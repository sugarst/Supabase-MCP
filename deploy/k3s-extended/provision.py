"""One-time provisioning for the example k3s extended instance. No secret is written to disk."""
import argparse
import base64
import json
from pathlib import Path
import re
import secrets
import subprocess
from urllib.parse import urlsplit

HERE = Path(__file__).resolve().parent
HOST = "supabase-db.supabase.svc.cluster.local"
CA = "/etc/generic-mcp/ca/example-ca.crt"


def run(*args, body=None, sensitive=False):
    cmd = ["kubectl", "--kubeconfig", config, "-n", "supabase", *args]
    result = subprocess.run(cmd, input=body, capture_output=True, encoding="utf-8", timeout=60)
    if result.returncode:
        raise RuntimeError("Secret operation failed" if sensitive else result.stderr[:500])
    return result.stdout.strip()


def db(name, sql):
    return run("exec", "-i", "supabase-db-0", "-c", "db", "--", "psql", "-XAtq",
               "-v", "ON_ERROR_STOP=1", "-U", "supabase_admin", name, body=sql)


def expand(path):
    return re.sub(r"^\\ir (.+)$", lambda m: (HERE / m[1]).read_text(encoding="utf-8"),
                  (HERE / path).read_text(encoding="utf-8"), flags=re.MULTILINE)


def get_key(name, key):
    value = run("get", "secret", name, "-o", "jsonpath={.data." + key + "}", sensitive=True)
    return base64.b64decode(value, validate=True).decode()


def provision_secret():
    name = "generic-mcp-extended-runtime"
    if run("get", "secret", name, "--ignore-not-found", "-o", "name"):
        raise RuntimeError("Runtime secret already exists, refusing to rotate credentials")
    meta = get_key("generic-mcp-runtime", "Database__ReadOnlyConnectionString")
    if not re.search(r"(?i)(?:^|;)\s*username\s*=\s*mcp_readonly\s*;", meta):
        raise RuntimeError("Unexpected reader")
    meta, replaced = re.subn(r"(?i)(^|;)\s*database\s*=\s*postgres\s*(;|$)",
                            r"\1Database=mcp_extended\2", meta)
    if replaced != 1 or "verifyfull" not in meta.lower() or CA not in meta or HOST not in meta:
        raise RuntimeError("Unexpected reader TLS configuration")
    source = urlsplit(get_key("sb-rest", "PGRST_DB_URI"))
    if (source.scheme not in ("postgres", "postgresql") or source.username != "authenticator"
            or source.hostname not in ("supabase-db", HOST) or not source.password):
        raise RuntimeError("Unexpected PostgREST source")
    uri = (f"postgresql://authenticator:{source.password}@{HOST}:5432/mcp_extended"
           f"?sslmode=verify-full&sslrootcert={CA}")
    secret = {"apiVersion": "v1", "kind": "Secret", "metadata": {"name": name},
              "stringData": {"metadata": meta, "postgrest": uri, "confirmation": secrets.token_urlsafe(48)}}
    run("create", "-f", "-", body=json.dumps(secret), sensitive=True)
    print("Created dedicated runtime secret")


def provision_db():
    if db("postgres", "select 1 from pg_database where datname='mcp_extended';"):
        raise RuntimeError("Database already exists, refusing to reinitialize")
    script = expand("database.sql")
    db("postgres", "create database mcp_extended template template0;")
    db("mcp_extended", script)
    print("Initialized mcp_extended")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--kubeconfig", required=True)
    parser.add_argument("operation", choices=["secret", "database", "storage"])
    options = parser.parse_args()
    config = options.kubeconfig
    if options.operation == "database":
        provision_db()
    elif options.operation == "secret":
        provision_secret()
    else:
        db("postgres", expand("storage.sql"))
        print("Installed policies for mcp-extended")
