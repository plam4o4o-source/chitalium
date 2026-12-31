# Помощни функции за пробния инсталатор: управляват истинските прозорци на CHITALIUM през UI Automation –
# същия интерфейс, който ползват екранните четци. Зареждат се с „. ./tools/build/UiAutomation.ps1“.
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

function Find-AppElement([string]$Id, [int]$Seconds = 60) {
  $byId = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
  $until = (Get-Date).AddSeconds($Seconds)
  while ((Get-Date) -lt $until) {
    foreach ($p in Get-Process Chitalium -ErrorAction SilentlyContinue) {
      $byProcess = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)
      foreach ($w in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $byProcess)) {
        try {
          $e = $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $byId)
          if ($e -and -not $e.Current.IsOffscreen) { return $e }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
      }
    }
    Start-Sleep -Milliseconds 500
  }
  return $null
}

function Wait-AppElement([string]$Id, [int]$Seconds = 60) {
  $e = Find-AppElement $Id $Seconds
  if (-not $e) { throw "Елементът $Id не се появи за $Seconds секунди." }
  return $e
}

function Set-AppText([string]$Id, [string]$Text) {
  (Wait-AppElement $Id).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
}

function Invoke-AppButton([string]$Id) {
  (Wait-AppElement $Id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
