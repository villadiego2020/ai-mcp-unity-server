param(
    [string]$UnityEditor = 'C:\Program Files\Unity\Hub\Editor\6000.0.75f1\Editor',
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$probe = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $env:TEMP ('AIUnityMCPServer-storageprobe-' + [guid]::NewGuid().ToString('N')) }
New-Item -ItemType Directory -Path $probe -Force | Out-Null
$data = Join-Path $UnityEditor 'Data'
$nunit = Join-Path $data 'Resources\PackageManager\BuiltInPackages\com.unity.ext.nunit\net40\unity-custom\nunit.framework.dll'
$harness = @'
using System;
namespace AIUnityMCPServer {
// Peripheral dependencies are not exercised by storage tests. All managed-session source is compiled unchanged.
internal static class MCPHandlers { internal static bool AllowWrites => true; }
internal static class MCPPackagePaths { internal static string ProjectRoot() => "unused"; }
class Probe {
static int Main(string[] args) {
    if (args.Length == 4 && args[0] == "cleanup") {
        // Explicit operator mode: the caller must verify ownership and authorize the selected build first.
        ManagedBuildCache.RemoveBuildData(args[1], args[2], bool.Parse(args[3]));
        Console.WriteLine("Selected disposable build data removed."); return 0;
    }
    if (args.Length != 0) throw new ArgumentException("Expected no arguments for tests or cleanup <storageRoot> <buildProject> <removeArtifact>.");
    var tests = new Tests.ManagedBuildCacheTests(); int count = 0;
    foreach (var method in tests.GetType().GetMethods()) {
        if (!Attribute.IsDefined(method, typeof(NUnit.Framework.TestAttribute))) continue;
        tests.SetUp();
        try { method.Invoke(tests, null); Console.WriteLine("PASS " + method.Name); count++; }
        finally { tests.TearDown(); }
    }
    Console.WriteLine("Passed " + count); return 0;
}}
}
'@
[IO.File]::WriteAllText((Join-Path $probe 'Probe.cs'), $harness)
$compilerArgs = @('/nologo', '/nostdlib+', '/langversion:preview', '/nowarn:0649,1701', '/target:exe', '/define:UNITY_EDITOR;UNITY_6000_0_OR_NEWER', ('/out:"' + $probe + '\probe.exe"'), ('/reference:"' + $nunit + '"'), ('/reference:"' + $data + '\Managed\Newtonsoft.Json.dll"'), ('/reference:"' + $data + '\MonoBleedingEdge\lib\mono\4.7.2-api\Facades\netstandard.dll"'))
foreach ($directory in @('Managed\UnityEngine', 'MonoBleedingEdge\lib\mono\4.7.2-api', 'MonoBleedingEdge\lib\mono\4.7.2-api\Facades')) {
    $compilerArgs += Get-ChildItem (Join-Path $data $directory) -File -Filter '*.dll' | ForEach-Object { '/reference:"' + $_.FullName + '"' }
}
$compilerArgs += Get-ChildItem (Join-Path $repo 'Editor\ManagedSessions'), (Join-Path $repo 'Runtime') -Recurse -File -Filter '*.cs' | Where-Object { $_.Name -ne 'ManagedSessionsWindow.cs' } | ForEach-Object { '"' + $_.FullName + '"' }
$compilerArgs += '"' + (Join-Path $repo 'Tests\Editor\ManagedBuildCacheTests.cs') + '"'
$compilerArgs += '"' + $probe + '\Probe.cs"'
[IO.File]::WriteAllLines((Join-Path $probe 'compile.rsp'), $compilerArgs)
$mono = Join-Path $data 'MonoBleedingEdge\bin\mono.exe'
& $mono (Join-Path $data 'MonoBleedingEdge\lib\mono\msbuild\Current\bin\Roslyn\csc.exe') ('@' + $probe + '\compile.rsp')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item -LiteralPath $nunit -Destination $probe
Copy-Item -LiteralPath (Join-Path $data 'Managed\Newtonsoft.Json.dll') -Destination $probe
$previousMonoPath = $env:MONO_PATH
try {
    $env:MONO_PATH = "$data\Managed\UnityEngine;$data\Managed"
    & $mono (Join-Path $probe 'probe.exe')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally { $env:MONO_PATH = $previousMonoPath }
Write-Output "Probe executable: $probe\probe.exe"
