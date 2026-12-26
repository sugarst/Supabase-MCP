# Supabase-MCP

[中文说明](README.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Apache-2.0](LICENSE)

**One Generic MCP service provides shared infrastructure for N domain-specific MCP services. Each domain service can expose multiple business tools.**

Generic MCP handles data access. Domain teams own their business rules and roll out tools through the gateway. Clients keep using the same `/mcp` endpoint. N counts domain services, and each team decides how many tools its service needs.

- **Supabase** stores data and enforces access permissions.
- **Generic MCP** provides reusable data access tools.
- **Business MCP services** implement business rules that can evolve independently.
- **Agent Router** aggregates tools behind a single endpoint and lets teams roll out new services gradually.
- **OpenTelemetry** provides optional observability. Enable it as needed.

For example, Order MCP calls Generic MCP to retrieve an order, then checks its amount and status. The same Order MCP could later add a shipping eligibility tool with its own permissions and data dependencies. The base route currently exposes only the order check as a business tool.

Built on .NET 10, Generic MCP restricts access to allowlisted tables and runs queries under the authenticated user's identity. The default configuration enables discovery, reads and CSV export. The orders example exposes seven generic read-only tools when the table is visible.

[Project article (Chinese)](https://supabase-mcp-story.neoncompass6.chatgpt.site/) · [Interactive architecture diagram (Chinese)](https://supabase-mcp-unified.neoncompass6.chatgpt.site/)

## Try it without a cluster

Use a .NET 10-capable SDK and Git. Run these commands at the repository root.

```sh
dotnet restore GenericMcp.slnx --locked-mode
dotnet test GenericMcp.slnx -c Release --no-restore
```

The development k3s gateway now uses .NET 10 delegation with PostgreSQL-backed sessions. Sign in to `mcp-pilot` using the `desktop` client and PKCE S256. Link your Supabase account via `POST /pilot/link` and use the same access token for `/mcp`. The development gateway supports token rotation for the same Keycloak session with a 30-minute idle timeout and an eight-hour binding limit. The optional local WorkBuddy connector renews tokens on demand. The `master` realm is for platform administration. See the [access and login guide](docs/access.md), [isolated k3s walkthrough](docs/第二阶段增强-k3s隔离验证与交付.md) and [functional acceptance report](docs/第二阶段增强-功能闭环验收.md). The live gateway remains read-only. The [30-minute report](docs/第二阶段增强-30分钟压测报告.md) covers an earlier build.

A Windows x64 self-contained WorkBuddy candidate is available for testing. Build it with `./tools/GenericMcp.WorkBuddy/Publish.ps1`, extract the ZIP and run `GenericMcp.WorkBuddy.exe --check-policy`. It targets the frozen read-only profile. Keep the approved connector for normal use until browser login and rollback have been verified. See the [migration checklist](docs/Python和Node.js技术栈统一迁移到.NET10技术方案.md).

The [frozen read-only catalog](catalog/phase2-readonly.json) covers seven Generic tools and one Order tool. CI compares both SDKs, the delegation rules, the gateway and the WorkBuddy client against this baseline. See the [local verification guide in Chinese](docs/Generic-MCP-只读工具契约与差异检查.md). The catalog does not grant runtime access.

## Connect a Supabase project

1. Use a dedicated development project. Review SQL permissions before applying [migrations](docs/migrations). For the orders example, prepare the table with an owner and tenant column, review 001, 002, 003 and 005, skip 004, and keep writes disabled. Never seed an existing database with 000. Custom tables require [generation and rebuilding](docs/SOP-新增暴露表.md).
2. Inject `Supabase__Url`, `Supabase__AnonKey`, `Database__ReadOnlyConnectionString` and `Auth__Supabase__Issuer` via a secret manager or the process environment. Use the HTTPS project URL, a publishable/anon key, a TLS metadata login and the exact issuer. Set `Auth__Supabase__JwksUrl` for JWKS, or `Auth__Supabase__TokenValidation=AuthServer` for legacy HS256. Never give the host a signing secret.
3. Run `dotnet run --project src/GenericMcp.Host --no-launch-profile --urls http://localhost:5180`. Check `/healthz`. An unauthenticated `/mcp` request should return 401. Use an MCP client with a user bearer token to initialize and list tools. Verify owner and tenant isolation with two users. Use HTTPS for remote access.

## Architecture and limitations

The direct host and the experimental gateway are separate deployment profiles. The [k3s templates](deploy/k3s/README.md) contain placeholders and enable role-controlled extensions. Review every value before deploying. Writing requires explicit confirmation and database policies. Never retry an uncertain write automatically.

The [order sample](samples/OrderMcp) consumes GenericMcp.Core as a package. The main solution does not run its tests. Follow the [two-solution build](docs/第二阶段-隔离原型与验收.md) and [gateway lab](docs/第二阶段-P1工程治理与隔离验收.md) instructions. The lab uses a privileged disposable node. The [target k3s deployment](docs/access.md) now serves the read-only gateway at `/mcp` only. Clients need Keycloak authentication and Supabase account linking. Desktop-client acceptance remains pending.

The optional documentation site builds locally with `npm --prefix site ci` and `npm --prefix site test`. See [third-party notices](THIRD_PARTY_NOTICES.md) before redistributing builds.
