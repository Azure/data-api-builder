function New-DabStarterTempDirectory {
    $tempPath = [System.IO.Path]::GetTempPath()
    if ($env:OS -ne 'Windows_NT') {
        $directory = mktemp -d (Join-Path $tempPath 'dab-starter-XXXXXXXXXX')
        if ($LASTEXITCODE -ne 0 -or -not $directory) {
            throw 'Could not create a private temporary deployment directory.'
        }
        return $directory
    }

    $directory = Join-Path $tempPath "dab-starter-$([guid]::NewGuid())"
    New-Item -ItemType Directory -Path $directory -ErrorAction Stop | Out-Null
    try {
        $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl = Get-Acl -LiteralPath $directory
        $acl.SetAccessRuleProtection($true, $false)
        $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
            $user, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.SetAccessRule($rule)
        Set-Acl -LiteralPath $directory -AclObject $acl -ErrorAction Stop
    }
    catch {
        [System.IO.Directory]::Delete($directory)
        throw
    }
    return $directory
}

function Remove-DabStarterTempDirectory {
    param([string]$Directory, [string[]]$FileNames)

    if ($Directory) {
        try {
            foreach ($fileName in $FileNames) {
                [System.IO.File]::Delete((Join-Path $Directory $fileName))
            }
            [System.IO.Directory]::Delete($Directory)
        }
        catch {
            Write-Warning "Could not remove temporary deployment files in '$Directory'. Delete the directory manually: $_"
        }
    }
}
