# Bootstrap a new, unregistered consumer from a clean, approved Partner example.
# Never run this as an R against an existing registration.
param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$Source=(Resolve-Path $Source).Path
$Destination=(New-Item -ItemType Directory $Destination).FullName
Push-Location $Destination
try {
    foreach ($file in '.gitignore','AGENTS.md','Directory.Build.props','Directory.Build.targets',
                       'Directory.Packages.props','NuGet.Config','result.schema.json','capabilities.lock.json') {
        Copy-Item -LiteralPath "$Source/$file" -Destination .
    }
    foreach ($project in 'Partner.Host','Partner.Tests') {
        New-Item -ItemType Directory $project | Out-Null
        Copy-Item "$Source/$project/*.cs","$Source/$project/*.csproj" -Destination $project
    }
    Copy-Item "$Source/Partner.Host/appsettings.json" Partner.Host
    $domains='Partner_order_seen.Domain','Partner_stock_seen.Domain'
    foreach ($domain in $domains) {
        New-Item -ItemType Directory $domain | Out-Null
        Copy-Item "$Source/Partner.Domain/Partner.Domain.csproj" "$domain/$domain.csproj"
    }
    foreach ($file in 'Partner.slnx','Partner.Host/Partner.Host.csproj') {
        Get-Content "$Source/$file" | ForEach-Object {
            if ($_.Contains('Partner.Domain')) {
                foreach ($domain in $domains) { $_.Replace('Partner.Domain',$domain) }
            } else { $_ }
        } | Set-Content $file
    }
    '{"specVersion":"1.1","sdk":"1.0.0-preview.1","hosting":"1.0.0-preview.2","verifier":"1.0.0-preview.2","contract":"visibility.v2"}' | Set-Content spec.lock.json
    $schema=Get-Content "$Source/task.schema.json" -Raw | ConvertFrom-Json
    $schema.properties.specVersion.const='1.1'
    $schema.properties.allowedFiles.items.pattern='^[A-Za-z][A-Za-z0-9_]*_[a-z][a-z0-9_]{0,63}\.Domain/[A-Za-z][A-Za-z0-9_]*\.cs$'
    $schema | ConvertTo-Json -Depth 20 | Set-Content task.schema.json
    $budget=(Get-Content "$Source/SPEC.md" -Raw).Split('## B15')[-1]
    @"
# Partner dual read v2

每个工具仅按 capabilities.lock.json 读取一行。不可见返回 not_visible。订单可见返回 order_visible。
库存可见且 available 达到批准的补货线时返回 stock_visible，低于补货线返回 replenish。
R 只许修改任务指定的 Partner_<工具名>.Domain 内已有规则，禁止改宿主、同伴工具、测试和锁。
必须使用固定版本 mcpbiz 和外部任务单。SDK 稳定向量与变化边界向量分别验证。

## B15$budget
"@ | Set-Content SPEC.md
    @'
namespace Partner_order_seen.Domain;

public static class OrderPolicy
{
    public static string Select() => "order_visible";
}
'@ | Set-Content Partner_order_seen.Domain/Policy.cs
    @'
namespace Partner_stock_seen.Domain;

public static class StockPolicy
{
    public static string Select(int available) => available >= 2 ? "stock_visible" : "replenish";
}
'@ | Set-Content Partner_stock_seen.Domain/Policy.cs
    (Get-Content "$Source/Partner.Host/CheckStock.cs" -Raw).Replace('using Partner.Domain;',
        'using Partner_order_seen.Domain;' + [Environment]::NewLine + 'using Partner_stock_seen.Domain;').Replace(
        'string visible)', 'Func<JsonElement, string> evaluate)').Replace(
        'VisibilityPolicy.Select(found, visible)',
        'found ? evaluate(row) : "not_visible"'
    ) | Set-Content Partner.Host/CheckStock.cs
    (Get-Content "$Source/Partner.Host/Program.cs" -Raw).Replace(
        'new Visibility(read, "order_visible")','new Visibility(read, _ => Partner_order_seen.Domain.OrderPolicy.Select())').Replace(
        'new Visibility(read, "stock_visible")','new Visibility(read, row => Partner_stock_seen.Domain.StockPolicy.Select(row.GetProperty("available").GetInt32()))').Replace('is "stock_visible"', 'is "stock_visible" or "replenish"') |
        Set-Content Partner.Host/Program.cs
    (Get-Content "$Source/Partner.Tests/CapabilityTests.cs" -Raw).Replace('Visibility(fixture, label)','Visibility(fixture, _ => label)') |
        Set-Content Partner.Tests/CapabilityTests.cs
    (Get-Content "$Source/Partner.Tests/CatalogTests.cs" -Raw).Replace('call.GetProperty("arguments").GetRawText()',
        'JsonSerializer.Serialize(new { id = call.GetProperty("arguments").GetProperty("id"), available = 10 })') |
        Set-Content Partner.Tests/CatalogTests.cs
    @'
public class BoundaryTests
{
    [Fact]
    public void StockBoundary()
    {
        Assert.Equal("replenish", Partner_stock_seen.Domain.StockPolicy.Select(1));
        Assert.Equal("stock_visible", Partner_stock_seen.Domain.StockPolicy.Select(10));
        if (Environment.GetEnvironmentVariable("EXPECTED_STOCK_AT_TWO") is { Length: > 0 } expected)
            Assert.Equal(expected, Partner_stock_seen.Domain.StockPolicy.Select(2));
    }
}
'@ | Set-Content Partner.Tests/BoundaryTests.cs
} finally { Pop-Location }
