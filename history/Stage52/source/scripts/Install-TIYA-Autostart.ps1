param(
  [Parameter(Mandatory=$true)][string]$DesktopExe,
  [Parameter(Mandatory=$true)][string]$RelayAgentExe
)
$ErrorActionPreference = 'Stop'
foreach ($path in @($DesktopExe, $RelayAgentExe)) {
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Executable not found: $path" }
}
$user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$desktopAction = New-ScheduledTaskAction -Execute $DesktopExe
$agentAction = New-ScheduledTaskAction -Execute $RelayAgentExe
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 5 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName 'TIYA POS - Desktop' -Action $desktopAction -Trigger $trigger -Settings $settings -Description 'Start TIYA POS after the store user signs in.' -Force | Out-Null
Register-ScheduledTask -TaskName 'TIYA POS - Relay Agent' -Action $agentAction -Trigger $trigger -Settings $settings -Description 'Start TIYA secure relay agent after the store user signs in.' -Force | Out-Null
Write-Host 'TIYA startup tasks registered for the current Windows user.'
Write-Warning 'The agent must run in the interactive store-user session for screen capture and input. Store relay secrets in a protected Windows secret store; do not put them in this script.'
