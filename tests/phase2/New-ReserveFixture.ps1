# Approved baseline for both SDK and rule-matrix tests. No edits to a registered consumer.
param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
dotnet new mcpbiz -n Reserve --service reserve --tool check_stock_v2 --target get_stock_items --key itemId --local-dev false -o $Destination --no-update-check
@'
namespace Reserve.Domain;

public static class Policy
{
    public static bool MeetsThreshold(int score) => StockPolicy.Sufficient(score, 1);
}
'@ | Set-Content "$Destination/Reserve.Domain/Policy.cs"
@'
namespace Reserve.Domain;

public static class StockPolicy
{
    public static bool Sufficient(int available, int required) =>
        required > 0 ? available - required >= 5 : throw new ArgumentException();
}
'@ | Set-Content "$Destination/Reserve.Domain/StockPolicy.cs"
# With one requested unit the stable positive vector must exceed both reserve thresholds.
foreach ($name in 'CatalogTests','PolicyTests') {
    $path = "$Destination/Reserve.Tests/$name.cs"
    $source = Get-Content $path -Raw
    $fixture = $source.Replace('? 5 : 10, hidden', '? 5 : 12, hidden').Replace('InlineData(10, true)', 'InlineData(12, true)')
    if ($fixture -ceq $source) { throw "Unexpected template fixture $name" }
    Set-Content $path $fixture
}
Copy-Item "$PSScriptRoot/ReserveVectors.cs.fixture" "$Destination/Reserve.Tests/ReserveVectors.cs"
