# Supabase-MCP

[中文说明](README.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Apache-2.0](LICENSE)

**One Generic MCP service provides shared infrastructure for N domain-specific MCP services. Each domain service can expose multiple business tools.**

Generic MCP handles data access. Domain teams own their business rules and roll out tools through the gateway. Clients keep using the same `/mcp` endpoint. N counts domain services, and each team decides how many tools its service needs.

- **Supabase** stores data and enforces access permissions.
- **Generic MCP** provides reusable data access tools.
- **Business MCP services** implement business rules that can evolve independently.
- **Entry, Delegation and the MCP gateway** handle the public endpoint, identity and authorization, and aggregation of approved tools respectively.
- **OpenTelemetry** provides optional observability. OTLP export is off by default and can be enabled per service. Database auditing stays active independently.

Deploy and verify Supabase first. Supabase Auth service is the default. Enterprise deployments also require a ready, independently managed Keycloak instance when selected. Teams can use any AI coding assistant with the [SDK and templates](templates/README.md). An [implementation release](deploy/k3s/overlays/README.md) patches just one registered business container. New tools, access changes and data projections require catalog review. The public MCP endpoint remains `/mcp`.

For example, Order MCP calls Generic MCP to retrieve an order, then checks its amount and status. The same Order MCP could later add a shipping eligibility tool with its own permissions and data dependencies. Order is an independent example.

Built on .NET 10, Generic MCP restricts access to allowlisted tables and runs queries under the authenticated user's identity. The empty platform advertises only three discovery tools. The independently deployed .NET gateway discovers approved business backends at runtime. Once the shared services have been upgraded, adding supported tables or columns and revoking access require an approved catalog change. Generic MCP, Delegation and the gateway reload the catalog in place. Database schema changes alone grant no access. See the [rollout and recovery guide](deploy/k3s/overlays/README.md).

[Project article (Chinese)](https://supabase-mcp-story.neoncompass6.chatgpt.site/) · [Interactive architecture diagram (Chinese)](https://supabase-mcp-unified.neoncompass6.chatgpt.site/)

## Try it without a cluster

Use a .NET 10-capable SDK and Git. Run these commands at the repository root.

```sh
dotnet restore GenericMcp.slnx --locked-mode
dotnet test GenericMcp.slnx -c Release --no-restore
```

## Architecture and deployment

[Supabase Auth service is the default](docs/MCP-统一认证-双模式接入.md). Users connect with a Supabase user access token or an enabled MCP PAT. For enterprise login, set `runtime.authMode` to `Keycloak` and link a Supabase data account. The WorkBuddy OAuth bridge takes both `-Origin` and `-Issuer`.

[Standard K3s deployments](deploy/k3s/overlays/README.md) reference an existing Supabase foundation and optional Keycloak through `runtime.foundations` in separate namespaces. PostgREST belongs to the Supabase foundation. Only `runtime.layout=IsolatedLab` provisions a self-contained stack.

Clients connect to the public `/mcp` endpoint. Delegation enforces the approved catalog and checks the active session or Keycloak identity events before issuing internal gateway tokens. Each business tool has a separate audit credential. Use an empty database and the [platform installer](docs/migrations/platform/install.sql). Review the [deployment guide](deploy/k3s/README.md) before providing secrets.

Build the Windows connector with `./tools/GenericMcp.WorkBuddy/Publish.ps1 -Bundle <directory> -ManifestSha256 <approved-digest>` and verify it with `GenericMcp.WorkBuddy.exe --check-policy`. See the [architecture plan](docs/Generic-MCP-全新架构与历史兼容清理技术方案.md) for outstanding environment checks. The [order](samples/OrderMcp) and [inventory](samples/InventoryMcp) solutions are tested separately.

The optional documentation site builds locally with `npm --prefix site ci` and `npm --prefix site test`. See [third-party notices](THIRD_PARTY_NOTICES.md) before redistributing builds.
