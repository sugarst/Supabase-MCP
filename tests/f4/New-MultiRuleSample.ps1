# Bootstrap a new, unregistered consumer from a clean, approved Partner example.
# Never run this as an R against an existing registration.
param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$Source=(Resolve-Path $Source).Path
$Destination=(New-Item -ItemType Directory $Destination).FullName
Push-Location $Destination
try {
    # Export the approved dual-template checkout. Project references and package locks stay intact.
    $archive = Join-Path (Split-Path $Destination) 'partner-source.zip'
    git -C $Source archive --format=zip "--output=$archive" HEAD
    Expand-Archive -LiteralPath $archive -DestinationPath $Destination
    $spec=Get-Content spec.lock.json -Raw | ConvertFrom-Json
    $spec.contract='visibility.v2'
    $spec | ConvertTo-Json | Set-Content spec.lock.json
    $cap = Get-Content capabilities.lock.json -Raw | ConvertFrom-Json
    $cap.tools[1].columns = @{id='uuid';available='integer'}
    $cap.tools[1].results += 'replenish'
    $cap | ConvertTo-Json -Depth 8 | Set-Content capabilities.lock.json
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
namespace Partner_stock_seen.Domain;

public static class StockPolicy
{
    public static string Select(int available) => available >= 2 ? "stock_visible" : "replenish";
}
'@ | Set-Content Partner_stock_seen.Domain/Policy.cs
    (Get-Content "$Source/Partner.Host/Program.cs" -Raw).Replace(
        'new Visibility(read, _ => Partner_stock_seen.Domain.StockPolicy.Select()', 'new StockVisibility(read, row => Partner_stock_seen.Domain.StockPolicy.Select(row.Available)').Replace(
        'is "stock_visible"', 'is "stock_visible" or "replenish"') | Set-Content Partner.Host/Program.cs
    (Get-Content "$Source/Partner.Host/ReadHandler.cs" -Raw).Replace('VisibleRow(Guid Id)', 'StockRow(Guid Id, int Available)').Replace('VisibleRow','StockRow').Replace('class Visibility(', 'class StockVisibility(') |
        Set-Content Partner.Host/StockVisibility.cs
    (Get-Content "$Source/Partner.Tests/CatalogTests.cs" -Raw).Replace('columns = BusinessMcp.ReadFacts.Columns<VisibleRow>()',
        'columns = tool == "stock_seen" ? BusinessMcp.ReadFacts.Columns<StockRow>() : BusinessMcp.ReadFacts.Columns<VisibleRow>()').Replace('call.GetProperty("arguments").GetRawText()',
        'call.GetProperty("name").GetString() == "get_stock_items" ? JsonSerializer.Serialize(new { id = call.GetProperty("arguments").GetProperty("id"), available = 10 }) : call.GetProperty("arguments").GetRawText()') |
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
