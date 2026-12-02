param(
  [switch]$Add,
  [switch]$Remove,
  [string]$Version,
  [string]$Installer,
  [string]$Log,
  [string]$Httpdocs  # tests: a copy of IIS\Httpdocs instead of the Management Server's
)
# Puts XProtect EdgeRec on the Management Server's administrator download page
# (http://<management server>/installation/admin/), at the bottom, so Recording Server, Event Server and Management
# Client computers can download the single installer from there; -Remove takes it off again.
#
# The page is built by the XProtect Download Manager from its configuration (IIS\Httpdocs\sscm.config.xml): EdgeRec is
# registered there as its own group, last on the Admin page, so it stays when the Download Manager builds the page
# again. The installer file goes where the page links to it, and the pages in every language get the group's block now.
# Run by the XProtect EdgeRec MSI on the Management Server computer (as SYSTEM).
$ErrorActionPreference = 'Stop'
$Group = 'XProtect EdgeRec Installer'
$Description = 'A single installer per server for XProtect EdgeRec, recording on the camera''s SD card. Run it on each Recording Server, Event Server and Management Client computer; it installs only what that computer needs.'
$crlf = "`r`n"

function Write-Log([string]$Text) {
  if ($Log) {
    try {
      New-Item -ItemType Directory -Force (Split-Path $Log) | Out-Null
      Add-Content -LiteralPath $Log -Value ('{0:s} {1}' -f (Get-Date), $Text) -Encoding UTF8
    } catch { }
  }
  Write-Output $Text
}

function Get-Httpdocs {
  $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\Milestone XProtect Management Server'
  $image = (Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).ImagePath
  if (-not $image) { return $null }
  $exe = ($image -replace '^\s*"([^"]+)".*$', '$1').Trim()
  Join-Path (Split-Path $exe) 'IIS\Httpdocs'
}

# --- sscm.config.xml -------------------------------------------------------------------------------------------------

function Get-Indent([System.Xml.XmlNode]$Node) {
  # The whitespace before a node, as the file has it ("\r\n    ").
  $prev = $Node.PreviousSibling
  if ($prev -and $prev.NodeType -eq [System.Xml.XmlNodeType]::Whitespace) { return $prev.Value }
  return $crlf
}

function Remove-Ours([System.Xml.XmlNode]$Parent) {
  foreach ($node in @($Parent.SelectNodes("group[@name='$Group']"))) {
    $prev = $node.PreviousSibling
    if ($prev -and $prev.NodeType -eq [System.Xml.XmlNodeType]::Whitespace) { [void]$Parent.RemoveChild($prev) }
    [void]$Parent.RemoveChild($node)
  }
}

function Add-Last([System.Xml.XmlDocument]$Doc, [System.Xml.XmlNode]$Parent, [string]$Xml) {
  # Appends an element after the parent's last element, indented like its siblings.
  $last = $null
  foreach ($child in $Parent.ChildNodes) { if ($child.NodeType -eq [System.Xml.XmlNodeType]::Element) { $last = $child } }
  $indent = if ($last) { Get-Indent $last } else { $crlf + '  ' }
  $fragment = $Doc.CreateDocumentFragment()
  $fragment.InnerXml = $Xml.Replace("`n", "`n" + $indent.TrimStart("`r", "`n")).Replace("`r`r", "`r")
  $ws = $Doc.CreateWhitespace($indent)
  if ($last) {
    $after = $last.NextSibling
    [void]$Parent.InsertBefore($ws, $after)
    [void]$Parent.InsertBefore($fragment, $after)
  } else {
    [void]$Parent.AppendChild($ws)
    [void]$Parent.AppendChild($fragment)
  }
}

function Cdata([string]$Text) { '<![CDATA[' + $Text + ']]>' }

function Update-Config([string]$Path, [bool]$Register) {
  $doc = New-Object System.Xml.XmlDocument
  $doc.PreserveWhitespace = $true
  $doc.Load($Path)
  $page = $doc.SelectSingleNode("/sscm/systems/system/pages/page[@name='Admin']/groups")
  $languages = @($doc.SelectNodes('/sscm/systems/system/visibility/languages/language'))
  $definitions = $doc.SelectSingleNode('/sscm/groups')
  if (-not $page -or -not $definitions) { throw "unexpected layout in $Path" }

  Remove-Ours $page
  foreach ($language in $languages) { $g = $language.SelectSingleNode('groups'); if ($g) { Remove-Ours $g } }
  Remove-Ours $definitions
  if ($Register) {
    Add-Last $doc $page "<group name=`"$Group`" />"
    foreach ($language in $languages) {
      $g = $language.SelectSingleNode('groups')
      if (-not $g) { continue }
      Add-Last $doc $g ("<group name=`"$Group`" visible=`"True`">`r`n  <versions>`r`n    <version name=`"$Version`" visible=`"True`">`r`n" +
        "      <elements>`r`n        <element name=`"All Languages`" visible=`"True`" />`r`n      </elements>`r`n    </version>`r`n  </versions>`r`n</group>")
    }
    $names = ($languages | ForEach-Object { "    <localizedstring language=`"$($_.GetAttribute('name'))`">$(Cdata $Group)</localizedstring>" }) -join "`r`n"
    $descriptions = ($languages | ForEach-Object { "    <localizedstring language=`"$($_.GetAttribute('name'))`">$(Cdata $Description)</localizedstring>" }) -join "`r`n"
    Add-Last $doc $definitions ("<group name=`"$Group`">`r`n  <localizednames>`r`n$names`r`n  </localizednames>`r`n" +
      "  <localizeddescriptions>`r`n$descriptions`r`n  </localizeddescriptions>`r`n  <versions>`r`n    <version name=`"$Version`">`r`n" +
      "      <localizednames />`r`n      <elements>`r`n        <element name=`"All Languages`" installerpath=`"XProtect-EdgeRec-$Version.msi`" language=`"en-US`" uninstallcommand=`"`">`r`n" +
      "          <localizednames>`r`n            <localizedstring language=`"en-US`">$(Cdata 'All Languages')</localizedstring>`r`n          </localizednames>`r`n" +
      "        </element>`r`n      </elements>`r`n    </version>`r`n  </versions>`r`n</group>")
  }

  $settings = New-Object System.Xml.XmlWriterSettings
  $settings.Encoding = New-Object System.Text.UTF8Encoding($true)
  $writer = [System.Xml.XmlWriter]::Create($Path, $settings)
  try { $doc.Save($writer) } finally { $writer.Close() }
}

# --- The pages -------------------------------------------------------------------------------------------------------

function Get-Block([int]$Index) {
  $href = "$Group/$Version/All Languages/en-US/XProtect-EdgeRec-$Version.msi"
  $text = [System.Net.WebUtility]::HtmlEncode($Description)
  ("`t`t<div class=`"c_blue_t`"><div class=`"c_blue_bl`"><div class=`"c_blue_br`"><div class=`"c_blue_tl`"><div class=`"c_blue_trSmall`"><div id=`"White`">$crlf" +
   "`t`t<table border=`"0`" cellspacing=0 cellpadding=0><tr><td width=`"100%`"><h2>$Group</h2></td></tr></table>$crlf" +
   "`t`t</div></div></div></div></div></div>$crlf" +
   "`t`t<div id=`"version$Index`" style=`"padding:0px;`"></div>$crlf" +
   "<div style=`"position:relative;`">$text<br /><br /></div>$crlf" +
   "`t`t<div style=`"position:relative; visibility:visible`" id=`"$($Index)_0`">$crlf" +
   "`t`t`t<h3>$Group $Version</h3>$crlf" +
   "`t`t`t<a href=`"$href`">All Languages</a><br>$crlf$crlf" +
   "`t`t`t<br>$crlf" +
   "`t`t</div>$crlf")
}

function Update-Page([string]$Path, [bool]$Register) {
  $utf8 = New-Object System.Text.UTF8Encoding($false)
  $html = [System.IO.File]::ReadAllText($Path, $utf8)
  $end = [regex]::Match($html, '(?m)^</td></tr></table>')
  $marker = "`t`t<div class=`"c_blue_t`">"
  $start = $html.IndexOf($marker)
  if (-not $end.Success -or $start -lt 0 -or $start -gt $end.Index) { Write-Log "  $([IO.Path]::GetFileName($Path)): layout not recognised, left as it is"; return }
  $section = $html.Substring($start, $end.Index - $start)
  $blocks = @($section -split [regex]::Escape($marker) | Where-Object { $_ -ne '' } | ForEach-Object { $marker + $_ })
  $kept = @($blocks | Where-Object { $_ -notmatch "<h2>$([regex]::Escape($Group))</h2>" })
  $new = ($kept -join '')
  if ($Register) { $new += Get-Block $kept.Count }
  $html = $html.Substring(0, $start) + $new + $html.Substring($end.Index)
  [System.IO.File]::WriteAllText($Path, $html, $utf8)
}

# --- Main ------------------------------------------------------------------------------------------------------------

$httpdocs = if ($Httpdocs) { $Httpdocs } else { Get-Httpdocs }
$config = if ($httpdocs) { Join-Path $httpdocs 'sscm.config.xml' } else { $null }
if (-not $config -or -not (Test-Path -LiteralPath $config)) { Write-Log "no Management Server download pages on this computer; nothing to do"; exit 0 }
$admin = Join-Path $httpdocs 'Admin'
$groupDir = Join-Path $admin $Group
$backup = "$config.edgerec-bak"
if (-not (Test-Path -LiteralPath $backup)) { Copy-Item -LiteralPath $config $backup }

try {
  if ($Add) {
    if (-not $Version) { throw '-Version is required' }
    $folder = Join-Path $groupDir "$Version\All Languages\en-US"
    $target = Join-Path $folder "XProtect-EdgeRec-$Version.msi"
    $cached = $Installer -and ($Installer -like "$env:windir\Installer\*")
    if ($Installer -and -not $cached -and (Test-Path -LiteralPath $Installer)) {
      New-Item -ItemType Directory -Force $folder | Out-Null
      Copy-Item -LiteralPath $Installer $target -Force
      Write-Log "installer copied to $target"
    }
    if (-not (Test-Path -LiteralPath $target)) {
      Write-Log "the installer file is not available here ($Installer); run the installer from a local copy on the Management Server to put it on the download page"
      exit 0
    }
    Get-ChildItem -LiteralPath $groupDir -Directory | Where-Object { $_.Name -ne $Version } | Remove-Item -Recurse -Force
    Update-Config $config $true
    foreach ($page in Get-ChildItem -LiteralPath $admin -Filter 'default-*.htm') { Update-Page $page.FullName $true }
    Write-Log "$Group $Version is on the administrator download page"
  } elseif ($Remove) {
    Update-Config $config $false
    foreach ($page in Get-ChildItem -LiteralPath $admin -Filter 'default-*.htm') { Update-Page $page.FullName $false }
    if (Test-Path -LiteralPath $groupDir) { Remove-Item -LiteralPath $groupDir -Recurse -Force }
    Write-Log "$Group removed from the administrator download page"
  }
} catch {
  Write-Log "download page not updated: $($_.Exception.Message)"
  exit 0
}
