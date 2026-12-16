[CmdletBinding()]
param([Parameter(Mandatory)][string]$Site, [switch]$CheckDialog)
$ErrorActionPreference='Stop'
$folder=(Resolve-Path -LiteralPath (Join-Path $Site "devices")).Path
function Read-ArmadaPeer([string]$area,[string]$id) {
    if($area -notin 'requests','approved' -or $id -cnotmatch '^hbr_[a-f0-9]{20}$'){throw 'Invalid device ID.'}
    $file=Join-Path "$folder\$area" ($id+'.json')
    $record=[IO.File]::ReadAllText($file)|ConvertFrom-Json
    if($record.Id -cne $id -or $record.Digest -cnotmatch '^[A-F0-9]{64}$' -or
        $record.Name -notmatch '^[\p{L}\p{N}._-]{1,64}$' -or $record.Ip -notmatch '^\d+\.\d+\.\d+\.\d+$' -or
        ('hbr_'+$record.Digest.Substring(0,20).ToLowerInvariant()) -cne $id) { throw 'Invalid device record.' }
    return $record
}
function Set-ArmadaPeer([string]$area,[string]$id,[string]$expected) {
    $record=Read-ArmadaPeer $area $id
    if ($record.Digest -cne $expected) {throw 'Device changed. Refresh before approving.'}
    $dest=if ($area -eq 'requests'){'approved'}else{'requests'}
    [IO.File]::Move("$folder\$area\$id.json","$folder\$dest\$id.json")
}
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[Windows.Forms.Application]::EnableVisualStyles()
$form=New-Object Windows.Forms.Form
$form.Text='Armada   /   LAN pairing'
$form.ClientSize=New-Object Drawing.Size(760,395)
$form.StartPosition='CenterScreen'
$form.FormBorderStyle='FixedDialog'
$form.MaximizeBox=$false
$form.BackColor=[Drawing.Color]::White
$form.Font=New-Object Drawing.Font('Segoe UI',10)
function Add-PairControl($kind,$caption,$x,$y,$w,$h){
    $control=New-Object ("Windows.Forms."+$kind)
    $control.Text=$caption
    $control.SetBounds($x,$y,$w,$h)
    $form.Controls.Add($control)
    return $control
}
$header=Add-PairControl Label 'Workers' 22 15 600 32
$header.Font=New-Object Drawing.Font('Segoe UI',14,[Drawing.FontStyle]::Bold)
$null=Add-PairControl Label 'Verify the name, IP and pairing ID with the operator before approving a worker.' 23 52 715 26
$table=Add-PairControl ListView '' 24 85 710 205
$table.View='Details'
$table.FullRowSelect=$true
$table.MultiSelect=$false
$table.HideSelection=$false
$table.GridLines=$true
$null=$table.Columns.Add('Status',95)
$null=$table.Columns.Add('Name',207)
$null=$table.Columns.Add('Address',167)
$null=$table.Columns.Add('Pairing ID',218)
$status=Add-PairControl Label 'Workers reconnect automatically after approval.' 24 302 715 30
$change=Add-PairControl Button 'Approve' 23 337 142 40
$change.Enabled=$false
$close=Add-PairControl Button 'Close' 592 337 142 40
$close.Add_Click({$form.Close()})
function Update-ArmadaPeers {
    $items=@()
    foreach ($group in 'requests','approved') {
        foreach ($entry in (Get-ChildItem -LiteralPath "$folder\$group" -File -Filter 'hbr_*.json')) {
            try {
                $r=Read-ArmadaPeer $group $entry.BaseName
                $items+=[PSCustomObject]@{Area=$group;Id=$r.Id;Name=$r.Name;Ip=$r.Ip;Code=$r.Digest.Substring(20,12);Digest=$r.Digest}
            } catch {continue}
        }
    }
    $stamp=($items|ForEach-Object {$_.Area+$_.Id+$_.Code}) -join ','
    if($stamp -ceq $script:pairStamp){return}
    $script:pairStamp=$stamp
    $table.BeginUpdate()
    $table.Items.Clear()
    foreach ($r in $items){
        $label=if($r.Area -eq 'requests'){'Pending'}else{'Approved'}
        $row=New-Object Windows.Forms.ListViewItem($label)
        $row.Tag=$r
        foreach($field in 'Name','Ip','Code'){[void]$row.SubItems.Add([string]$r.$field)}
        $row.ForeColor=if ($r.Area -eq 'requests'){[Drawing.Color]::DarkOrange}else{[Drawing.Color]::SeaGreen}
        [void]$table.Items.Add($row)
    }
    $table.EndUpdate()
    $change.Enabled=$false
    if(!$items.Count){$status.Text='Waiting for requests. Run the installer on a worker.'}
    else{$status.Text='Select a device to approve or revoke. Check online status in Armada.'}
}
$table.Add_SelectedIndexChanged({
    $change.Enabled=($table.SelectedItems.Count -eq 1)
    if($change.Enabled){$change.Text=if($table.SelectedItems[0].Tag.Area -eq 'requests'){'Approve'}else{'Revoke'}}
})
$change.Add_Click({
    if($table.SelectedItems.Count -ne 1){return}
    $sel=$table.SelectedItems[0].Tag
    $tip=$change.Text+"  "+$sel.Name+[Environment]::NewLine+$sel.Ip+'     '+$sel.Code
    if([Windows.Forms.MessageBox]::Show($form,$tip,'Confirm device','YesNo','Question','Button2') -ne 'Yes'){return}
    try {
        Set-ArmadaPeer $sel.Area $sel.Id $sel.Digest
        Update-ArmadaPeers
        $status.Text=if($sel.Area -eq 'requests'){'Approved. The worker will reconnect automatically.'}else{'Revoked. The worker must be approved again before reconnecting.'}
    } catch { $status.Text='Check that the request still exists and try again.' }
})
$timer=New-Object Windows.Forms.Timer
$timer.Interval=2000
$timer.Add_Tick({Update-ArmadaPeers})
$script:pairStamp=$null
Update-ArmadaPeers
if ($CheckDialog) {Write-Host "Pairing controls OK, rows $($table.Items.Count)"}
else { $timer.Start();[void]$form.ShowDialog() }
$timer.Dispose()
$form.Dispose()
