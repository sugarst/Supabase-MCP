param([Parameter(Mandatory)][string]$Origin)
$ErrorActionPreference = 'Stop'
$options = @('-Origin', $Origin)
& "$PSScriptRoot/GenericMcp.WorkBuddy.exe" @options
exit $LASTEXITCODE
