param(
  [switch]$Add,
  [switch]$Remove,
  [string]$Version,
  [string]$Installer,
  [string]$Log,
  [string]$Httpdocs  # tests: a copy of IIS\Httpdocs instead of the Management Server's
)
# Puts EdgeRec for XProtect on the Management Server's administrator download page
# (http://<management server>/installation/admin/), at the bottom, so Recording Server, Event Server and Management
# Client computers can download the single installer from there; -Remove takes it off again.
#
# The page is built by the XProtect Download Manager from its configuration (IIS\Httpdocs\sscm.config.xml): EdgeRec is
# registered there as its own group, last on the Admin page, so it stays when the Download Manager builds the page
# again. The installer file goes where the page links to it, and the pages in every language get EdgeRec's block now:
# a Solutions Central banner (navy, with the Solutions Central mark) instead of XProtect's blue bar, because EdgeRec is
# not a Milestone product. The group's name and description say so too, for when the Download Manager builds the page.
# Run by the EdgeRec for XProtect MSI on the Management Server computer (as SYSTEM).
$ErrorActionPreference = 'Stop'
$Group = 'EdgeRec for XProtect Installer (Solutions Central)'
$Title = 'EdgeRec for XProtect Installer'
$Legacy = @('XProtect EdgeRec Installer')  # the group's name before 0.10; taken off when found
$Description = 'EdgeRec for XProtect records video on the cameras'' SD cards. Run this single installer on each Recording Server, Event Server and Management Client computer; it installs only what that computer needs. Third-party software from Solutions Central, not a Milestone product.'
$OwnStart = '<!-- EdgeRec for XProtect (Solutions Central) -->'
$OwnEnd = '<!-- /EdgeRec for XProtect -->'
# The Solutions Central mark: an open ring around a dot.
$Mark = '<svg width="15" height="15" viewBox="0 0 108 108" style="display:block"><path d="M85.21 25.9 A42 42 0 1 0 85.21 82.1" fill="none" stroke="#ffffff" stroke-width="16" stroke-linecap="round"/><circle cx="54" cy="54" r="15" fill="#3987e5"/></svg>'
$crlf = "`r`n"

function Get-FileName([string]$V) { "EdgeRec-for-XProtect-$V.msi" }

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
  foreach ($name in @($Group) + $Legacy) {
    foreach ($node in @($Parent.SelectNodes("group[@name='$name']"))) {
      $prev = $node.PreviousSibling
      if ($prev -and $prev.NodeType -eq [System.Xml.XmlNodeType]::Whitespace) { [void]$Parent.RemoveChild($prev) }
      [void]$Parent.RemoveChild($node)
    }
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
      "      <localizednames />`r`n      <elements>`r`n        <element name=`"All Languages`" installerpath=`"$(Get-FileName $Version)`" language=`"en-US`" uninstallcommand=`"`">`r`n" +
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
  # EdgeRec's own banner (not XProtect's blue bar), then the same version block the Download Manager writes.
  $href = "$Group/$Version/All Languages/en-US/$(Get-FileName $Version)"
  $text = [System.Net.WebUtility]::HtmlEncode($Description)
  ("`t`t$OwnStart$crlf" +
   "`t`t<div style=`"background-color:#0f1a30; border-radius:4px; padding:3px 8px 3px 6px;`">$crlf" +
   "`t`t<table border=`"0`" cellspacing=0 cellpadding=0 width=`"100%`"><tr>" +
   "<td width=`"15`" style=`"padding-right:6px;`">$Mark</td>" +
   "<td><h2 style=`"color:#ffffff;`">$Title</h2></td>" +
   "<td align=`"right`" style=`"color:#a9c8f2; font-size:10px; white-space:nowrap;`">Solutions Central &middot; Not a Milestone Product</td>" +
   "</tr></table>$crlf" +
   "`t`t</div>$crlf" +
   "`t`t<div id=`"version$Index`" style=`"padding:0px;`"></div>$crlf" +
   "<div style=`"position:relative;`">$text<br /><br /></div>$crlf" +
   "`t`t<div style=`"position:relative; visibility:visible`" id=`"$($Index)_0`">$crlf" +
   "`t`t`t<h3>$Title $Version</h3>$crlf" +
   "`t`t`t<a href=`"$href`">All Languages</a><br>$crlf$crlf" +
   "`t`t`t<br>$crlf" +
   "`t`t</div>$crlf" +
   "`t`t$OwnEnd$crlf")
}

function Update-Page([string]$Path, [bool]$Register) {
  $utf8 = New-Object System.Text.UTF8Encoding($false)
  $html = [System.IO.File]::ReadAllText($Path, $utf8)
  # EdgeRec's own block, as an earlier run wrote it.
  $html = [regex]::Replace($html, "(?s)`t`t$([regex]::Escape($OwnStart)).*?$([regex]::Escape($OwnEnd))\r?\n", '')
  $end = [regex]::Match($html, '(?m)^</td></tr></table>')
  $marker = "`t`t<div class=`"c_blue_t`">"
  $start = $html.IndexOf($marker)
  if (-not $end.Success -or $start -lt 0 -or $start -gt $end.Index) { Write-Log "  $([IO.Path]::GetFileName($Path)): layout not recognised, left as it is"; return }
  $section = $html.Substring($start, $end.Index - $start)
  $blocks = @($section -split [regex]::Escape($marker) | Where-Object { $_ -ne '' } | ForEach-Object { $marker + $_ })
  # Also EdgeRec as an XProtect bar: from before 0.10, or from the Download Manager building the page from the config.
  $names = (@($Group) + $Legacy | ForEach-Object { [regex]::Escape($_) }) -join '|'
  $kept = @($blocks | Where-Object { $_ -notmatch "<h2>(?:$names)</h2>" })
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
  foreach ($name in $Legacy) {
    $old = Join-Path $admin $name
    if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force; Write-Log "removed $name (from before 0.10)" }
  }
  if ($Add) {
    if (-not $Version) { throw '-Version is required' }
    $folder = Join-Path $groupDir "$Version\All Languages\en-US"
    $target = Join-Path $folder (Get-FileName $Version)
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
