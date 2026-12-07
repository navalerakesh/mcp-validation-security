param(
    [Parameter(Mandatory)][ValidateSet('CreateDirectory', 'AssertFile')][string]$Operation,
    [Parameter(Mandatory)][string]$Path
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
if ($Operation -eq 'CreateDirectory') {
    if (Test-Path -LiteralPath $Path) { throw 'Fixture private directory must be new.' }
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetOwner($sid)
    $security.SetAccessRuleProtection($true, $false)
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,
        [Security.AccessControl.FileSystemRights]::FullControl,
        [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit',
        [Security.AccessControl.PropagationFlags]::None,
        [Security.AccessControl.AccessControlType]::Allow)
    $security.AddAccessRule($rule)
    [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($Path), $security)
} else {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $security = [IO.FileSystemAclExtensions]::GetAccessControl($stream)
        if (-not $sid.Equals($security.GetOwner([Security.Principal.SecurityIdentifier])) -or
            -not $security.AreAccessRulesProtected) { throw 'Journal ownership/protection mismatch.' }
        $rules = $security.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        if ($rules.Count -ne 1 -or $rules[0].IsInherited -or
            -not $sid.Equals($rules[0].IdentityReference) -or
            $rules[0].AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
            $rules[0].FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl) {
            throw 'Journal ACL must contain only explicit current-user full control.'
        }
    } finally { $stream.Dispose() }
}
