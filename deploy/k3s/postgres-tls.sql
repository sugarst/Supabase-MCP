\set ON_ERROR_STOP on

alter system set ssl_cert_file = '/var/lib/postgresql/data/generic-mcp-tls/server.crt';
alter system set ssl_key_file = '/var/lib/postgresql/data/generic-mcp-tls/server.key';
alter system set ssl = on;
select pg_reload_conf();
