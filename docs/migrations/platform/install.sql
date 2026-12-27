-- New database only. Run as the database owner with psql -X.
\set ON_ERROR_STOP on
\ir 000_preflight.sql
\ir 001_registry.sql
\ir 006_select_rows.sql
\ir 009_permissions.sql
\ir 010_audit.sql
\ir 011_audit_lifecycle.sql
\ir 012_identity_bindings.sql
\ir 013_delegation_sessions.sql
\ir 014_delegation_grants.sql
\ir 015_delegation_lifecycle.sql
\ir 017_binding_recovery.sql
\ir 020_revocation.sql
\ir 023_catalog_governance.sql
\ir 024_identity_guard.sql
\ir 025_personal_tokens.sql
\ir 026_portal_sessions.sql
\ir 027_delegation_reservations.sql
