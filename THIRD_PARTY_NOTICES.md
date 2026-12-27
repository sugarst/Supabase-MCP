# 第三方软件与再分发说明

Apache-2.0 适用于本项目自有代码及文档。依赖、镜像和商标归各自权利人所有。GenericMcp.Core 从 0.3.1 开始采用 Apache-2.0，已发出的 MIT 授权继续有效。

## 源码依赖审查

[依赖清单](third-party.csv)按生态、名称、版本和许可声明去重，覆盖主项目、业务 SDK、订单与库存示例、测试、工具和文档站，包含传递依赖和 npm 可选平台包。每次更新依赖后应复查差异。审查依据为仓库锁文件与本地包声明，未将这些依赖源码复制进本仓库。

| 范围 | 发现 | 处理 |
| --- | --- | --- |
| NuGet 110 组 | MIT 82（含一项许可 URL）、Apache-2.0 24、BSD-3-Clause 3、PostgreSQL 1 | MCP SDK、Keycloak Admin SDK 和 OpenTelemetry 使用 Apache-2.0，Supabase 客户端为 MIT，Npgsql 使用 PostgreSQL。治理工具新增 Microsoft.Data.Sqlite、SQLitePCLRaw 及 YamlDotNet，分发时一并核对 SQLite 原生库。保留适用声明 |
| npm 367 组 | 包含 MIT、Apache-2.0、ISC、BSD、BlueOak、CC0、0BSD 等声明 | 仅从锁文件还原。静态站点可能包含浏览器端脚本、字体、搜索资源，发布时检查实际产物 |
| 有额外条件的 npm 包 | lightningcss 系列 12 项 MPL-2.0，elkjs 1 项 EPL-2.0，sharp 平台与 libvips 14 项含 LGPL-3.0-or-later | 保留各自条款。避免直接发布 node_modules。若交付这些组件或修改版，按实际链接与分发方式审查源码获取、修改声明及可重新链接要求。参见 [MPL](https://www.mozilla.org/MPL/2.0/)、[EPL](https://www.eclipse.org/legal/epl-2.0/)、[LGPL](https://www.gnu.org/licenses/lgpl-3.0.html) |

按 [CI](.github/workflows/ci.yml) 的顺序还原主解决方案，打包本地依赖，还原 OrderMcp、InventoryMcp 和 `tests/DatabaseChecks`，随后在仓库根目录执行 `dotnet run --file tools/scripts/Licenses.cs`。工具读取项目锁、还原结果、本地 nuspec 和文档站 npm 锁文件，无需安装 npm 包。CI 将生成结果与仓库清单逐字节比对。新增、未知或复合许可逐项复核。此表描述上游声明，不代替二进制发布所需的完整许可证文本。

## 运行与测试组件

以下按上游项目核查。具体版本和摘要以 Dockerfile、[隔离编排](tests/GenericMcp.K3s.Runner/LabPlan.cs)与[下载清单](tests/GenericMcp.Integration.Runner/p0-pins.json)为准。源码仓库仅引用外部制品。镜像可能包含额外系统库、字体、原生二进制及不同授权版本。

| 主要上游 | 项目级许可及注意事项 |
| --- | --- |
| [.NET 容器](https://github.com/dotnet/dotnet-docker)、[Nginx](https://github.com/nginx/nginx) | 构建仓库 MIT、Nginx BSD-2-Clause。保留发行镜像自带通知，独立审查基础层 |
| [PostgreSQL](https://www.postgresql.org/about/licence/)、[PostgREST](https://github.com/PostgREST/postgrest)、[Auth](https://github.com/supabase/auth)、[Edge Runtime](https://github.com/supabase/edge-runtime)、[Storage](https://github.com/supabase/storage) | PostgreSQL License、MIT、MIT、MIT、Apache-2.0 |
| [Keycloak](https://github.com/keycloak/keycloak)、[k3s](https://github.com/k3s-io/k3s)、[Gateway API](https://github.com/kubernetes-sigs/gateway-api)、[Envoy Gateway](https://github.com/envoyproxy/gateway)、[Envoy](https://github.com/envoyproxy/envoy)、[Agent Router](https://github.com/theagentrouter/agent-router) | Apache-2.0。[Traefik](https://github.com/traefik/traefik) 为 MIT |
| [Collector Contrib](https://github.com/open-telemetry/opentelemetry-collector-contrib)、[VictoriaMetrics 与 vmagent](https://github.com/VictoriaMetrics/VictoriaMetrics) | Apache-2.0，限本项目所用社区组件 |
| [BusyBox](https://busybox.net/license.html)、[Inspector](https://github.com/modelcontextprotocol/inspector/blob/main/LICENSE)、[PyYAML](https://github.com/yaml/pyyaml)、[Gitleaks](https://github.com/gitleaks/gitleaks) | BusyBox 为 GPLv2，隔离探针按需拉取。Inspector 涉及 MIT 至 Apache-2.0 过渡，按镜像对应版本核对。PyYAML 和 Gitleaks 为 MIT |

## 发布检查

本次范围是源码仓库。若另发容器、离线包、站点或安装包，先按固定摘要生成实际制品的 SBOM，核对依赖及基础层，随包提供所需版权声明、许可全文、NOTICE 及适用源码或源码获取方式。未核清的制品不随源码发布。
