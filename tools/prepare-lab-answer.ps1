param(
    [string]$VmName = 'AppRoute-Lab',
    [string]$Root = 'C:\Hyper-V\AppRoute-Lab',
    [string]$CredentialPath = ''
)

$ErrorActionPreference = 'Stop'

$vmName = $VmName
$root = $Root
$answerDir = Join-Path $root 'answer'
$answerPath = Join-Path $answerDir 'Autounattend.xml'
$answerIso = Join-Path $root 'AppRoute-Lab-Autounattend.iso'
$credentialPath = if ([string]::IsNullOrWhiteSpace($CredentialPath)) {
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\docs\lab-credentials.txt'))
} else {
    $CredentialPath
}

if ((Get-VM -Name $vmName -ErrorAction Stop).State -ne 'Off') { throw 'VM must be off' }
if (Test-Path -LiteralPath $credentialPath) { throw 'Credential file already exists' }
if (Test-Path -LiteralPath $answerIso) { throw 'Answer ISO already exists' }
New-Item -ItemType Directory -Path $answerDir -Force | Out-Null

$random = New-Object byte[] 24
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($random) } finally { $rng.Dispose() }
$password = 'ApR!' + [Convert]::ToBase64String($random).TrimEnd('=').Replace('+', 'A').Replace('/', 'B')
$credentialText = "VM: $vmName`r`nUser: .\labadmin`r`nPassword: $password`r`nCreated: 2026-12-01`r`n"
[IO.File]::WriteAllText($credentialPath, $credentialText, [Text.UTF8Encoding]::new($false))

$acl = Get-Acl -LiteralPath $credentialPath
$acl.SetAccessRuleProtection($true, $false)
$userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
$rule = New-Object Security.AccessControl.FileSystemAccessRule($userSid, 'FullControl', 'Allow')
$acl.AddAccessRule($rule)
Set-Acl -LiteralPath $credentialPath -AclObject $acl

$xml = @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
  <settings pass="windowsPE">
    <component name="Microsoft-Windows-International-Core-WinPE" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <SetupUILanguage><UILanguage>en-US</UILanguage></SetupUILanguage>
      <InputLocale>en-US</InputLocale><SystemLocale>en-US</SystemLocale><UILanguage>en-US</UILanguage><UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <DiskConfiguration>
        <Disk wcm:action="add">
          <DiskID>0</DiskID><WillWipeDisk>true</WillWipeDisk>
          <CreatePartitions>
            <CreatePartition wcm:action="add"><Order>1</Order><Type>EFI</Type><Size>260</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>2</Order><Type>MSR</Type><Size>16</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>3</Order><Type>Primary</Type><Extend>true</Extend></CreatePartition>
          </CreatePartitions>
          <ModifyPartitions>
            <ModifyPartition wcm:action="add"><Order>1</Order><PartitionID>1</PartitionID><Label>System</Label><Format>FAT32</Format></ModifyPartition>
            <ModifyPartition wcm:action="add"><Order>2</Order><PartitionID>3</PartitionID><Label>Windows</Label><Letter>C</Letter><Format>NTFS</Format></ModifyPartition>
          </ModifyPartitions>
        </Disk>
        <WillShowUI>OnError</WillShowUI>
      </DiskConfiguration>
      <ImageInstall>
        <OSImage>
          <InstallFrom><MetaData wcm:action="add"><Key>/IMAGE/INDEX</Key><Value>1</Value></MetaData></InstallFrom>
          <InstallTo><DiskID>0</DiskID><PartitionID>3</PartitionID></InstallTo>
          <WillShowUI>OnError</WillShowUI>
        </OSImage>
      </ImageInstall>
      <UserData><AcceptEula>true</AcceptEula><FullName>AppRoute Lab</FullName><Organization>AppRoute Lab</Organization></UserData>
    </component>
  </settings>
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <ComputerName>APPROUTE-LAB</ComputerName><TimeZone>Russian Standard Time</TimeZone>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <InputLocale>en-US</InputLocale><SystemLocale>en-US</SystemLocale><UILanguage>en-US</UILanguage><UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <UserAccounts><LocalAccounts><LocalAccount wcm:action="add"><Name>labadmin</Name><Group>Administrators</Group><Password><Value>$password</Value><PlainText>true</PlainText></Password></LocalAccount></LocalAccounts></UserAccounts>
      <OOBE><HideEULAPage>true</HideEULAPage><HideOEMRegistrationScreen>true</HideOEMRegistrationScreen><HideOnlineAccountScreens>true</HideOnlineAccountScreens><HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE><ProtectYourPC>3</ProtectYourPC></OOBE>
    </component>
  </settings>
</unattend>
"@
[IO.File]::WriteAllText($answerPath, $xml, [Text.UTF8Encoding]::new($false))
[xml]$parsed = [IO.File]::ReadAllText($answerPath)

$isoWriter = @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public static class LabIsoWriter {
    public static void Save(object source, string path) {
        IntPtr unknown = Marshal.GetIUnknownForObject(source);
        IntPtr pointer = IntPtr.Zero;
        IntPtr count = Marshal.AllocHGlobal(4);
        try {
            Guid iid = new Guid("0000000c-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref iid, out pointer));
            IStream stream = (IStream)Marshal.GetTypedObjectForIUnknown(pointer, typeof(IStream));
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) {
                byte[] buffer = new byte[65536];
                while (true) {
                    stream.Read(buffer, buffer.Length, count);
                    int read = Marshal.ReadInt32(count);
                    if (read == 0) break;
                    file.Write(buffer, 0, read);
                }
            }
        } finally {
            Marshal.FreeHGlobal(count);
            if (pointer != IntPtr.Zero) Marshal.Release(pointer);
            Marshal.Release(unknown);
        }
    }
}
'@
Add-Type -TypeDefinition $isoWriter
$fsi = New-Object -ComObject IMAPI2FS.MsftFileSystemImage
$fsi.FileSystemsToCreate = 3
$fsi.VolumeName = 'APPROUTE_ANSWER'
$fsi.Root.AddTree($answerDir, $false)
$result = $fsi.CreateResultImage()
[LabIsoWriter]::Save($result.ImageStream, $answerIso)

Write-Output "Credential file: $credentialPath"
Write-Output "Answer ISO: $answerIso"
Write-Output "Answer ISO bytes: $((Get-Item -LiteralPath $answerIso).Length)"
