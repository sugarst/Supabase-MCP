param([Parameter(Mandatory)][string]$Origin, [switch]$AutoDiscover)
$ErrorActionPreference = 'Stop'
$options = @('-Origin', $Origin)
if ($AutoDiscover) { $options += '-AutoDiscover' }
& "$PSScriptRoot/GenericMcp.WorkBuddy.exe" @options
exit $LASTEXITCODE
