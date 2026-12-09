#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Position = 0, Mandatory)]
    [ValidateSet('Setup', 'Verify', 'Shell', 'Stop')]
    [string] $Action,
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [string] $WorkingDirectory,
    [switch] $Interactive
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'This prototype provisioning script currently supports Windows only.' }

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\..'))
$stateDirectory = Join-Path $repositoryRoot 'artifacts\agent-mode'
$cacheDirectory = Join-Path $stateDirectory 'cache'
$bootstrap = Join-Path $repositoryRoot '.dotnet\dotnet.exe'
$toolDirectory = Join-Path $stateDirectory 'tools'
$buildx = Join-Path $toolDirectory 'dotnet-buildx.exe'
$testx = Join-Path $toolDirectory 'dotnet-testx.exe'
$packageVersion = '11.13.95-preview'
$packageSha256 = '1943AC8A7FE8B8BE7D41A0334A39600C5742890FD2E37F222079B8ECD76D5ABF'
$testxPackageSha256 = 'E259187D3875C4CEAE5899FACA982B8EA1B239536194E1D5200BBCD938BB16E0'
$package = Join-Path $toolDirectory ".store\microsoft.dotnet.buildx\$packageVersion\microsoft.dotnet.buildx\$packageVersion\microsoft.dotnet.buildx.$packageVersion.nupkg"
$testxPackage = Join-Path $toolDirectory ".store\microsoft.dotnet.testx\$packageVersion\microsoft.dotnet.testx\$packageVersion\microsoft.dotnet.testx.$packageVersion.nupkg"
$packagedServer = Join-Path (Split-Path $package) 'tools\net10.0\any\server'
$testxPackagedServer = Join-Path (Split-Path $testxPackage) 'tools\net10.0\any\server'
$serverDirectory = Join-Path $stateDirectory "build-server\$packageVersion"
$serverHost = Join-Path $serverDirectory 'buildx-server.exe'
$feed = 'https://devdiv.pkgs.visualstudio.com/_packaging/dotnet-core-internal-tooling/nuget/v3/index.json'
$redist = Join-Path $repositoryRoot "artifacts\bin\redist\$Configuration\dotnet"
$hostPath = Join-Path $redist 'dotnet.exe'
$sample = Join-Path $stateDirectory 'sample'
$project = Join-Path $sample 'Sample.csproj'
$testSample = Join-Path $stateDirectory 'test-sample'
$testProject = Join-Path $testSample 'AgentMode.Tests.csproj'
$savedEnvironment = [Environment]::GetEnvironmentVariables()
$results = [Collections.Generic.List[object]]::new()

function Invoke-Checked([string] $Executable, [string[]] $Arguments) {
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable exited with code $LASTEXITCODE." }
}

function Invoke-Captured([string] $Executable, [string[]] $Arguments, [string] $Directory) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $Directory
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        if (-not $process.Start()) { throw "Could not start $Executable." }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(180000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw "$Executable exceeded the three-minute smoke-test timeout."
        }
        $streams = [Threading.Tasks.Task]::WhenAll([Threading.Tasks.Task[]]@($stdout, $stderr))
        if (-not $streams.Wait(10000)) {
            $process.StandardOutput.Dispose()
            $process.StandardError.Dispose()
            throw "Process $($process.Id) exited with code $($process.ExitCode), but inherited output handles did not close within ten seconds."
        }
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            StdOut = $stdout.GetAwaiter().GetResult()
            StdErr = $stderr.GetAwaiter().GetResult()
        }
    }
    finally { $process.Dispose() }
}

function Check([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

function Assert-PinnedTools([switch] $AllowMissing) {
    $result = Invoke-Captured $bootstrap @('tool', 'list', '--tool-path', $toolDirectory, '--format', 'json') $repositoryRoot
    Check ($result.ExitCode -eq 0) "Could not inspect the installed tool version: $($result.StdErr)"
    $tools = @(($result.StdOut | ConvertFrom-Json).data)
    foreach ($expected in @(
        @{ Id = 'microsoft.dotnet.buildx'; Command = 'dotnet-buildx'; Executable = $buildx; Package = $package; Hash = $packageSha256 },
        @{ Id = 'microsoft.dotnet.testx'; Command = 'dotnet-testx'; Executable = $testx; Package = $testxPackage; Hash = $testxPackageSha256 }
    )) {
        $installed = @($tools | Where-Object packageId -EQ $expected.Id)
        if ($AllowMissing -and $installed.Count -eq 0 -and
            -not (Test-Path -LiteralPath $expected.Package) -and -not (Test-Path -LiteralPath $expected.Executable)) { continue }
        Check ($installed.Count -eq 1) "The private tool directory must contain $($expected.Id) $packageVersion."
        Check ($installed[0].version -ceq $packageVersion) "Expected $($expected.Id) $packageVersion; found $($installed[0].version). Automatic updates are not supported."
        Check ($installed[0].commands -contains $expected.Command) 'The pinned tool command is missing.'
        Check ((Test-Path -LiteralPath $expected.Package) -and (Test-Path -LiteralPath $expected.Executable)) 'The pinned tool installation is incomplete.'
        Check ((Get-FileHash -LiteralPath $expected.Package -Algorithm SHA256).Hash -ceq $expected.Hash) 'The installed package differs from the checked-in SHA-256 pin. Refusing to use it.'
    }
    if ((Test-Path -LiteralPath $packagedServer) -and (Test-Path -LiteralPath $testxPackagedServer)) {
        foreach ($file in Get-ChildItem -LiteralPath $packagedServer -File) {
            $other = Join-Path $testxPackagedServer $file.Name
            Check ((Test-Path -LiteralPath $other) -and
                (Get-FileHash -LiteralPath $other -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) "BuildX/TestX server payloads differ: $($file.Name)"
        }
    }
}

function Run-Check([string] $Name, [string[]] $Arguments, [bool] $Dispatch, [bool] $Success = $true,
    [string] $Tool = 'buildx', [string] $Directory = $sample) {
    $result = Invoke-Captured $hostPath $Arguments $Directory
    $text = $result.StdOut + $result.StdErr
    $text | Set-Content -LiteralPath (Join-Path $stateDirectory "$Name.log")
    Write-Host "[$Name] exit=$($result.ExitCode)"
    Write-Host $text.TrimEnd()
    Check (($result.ExitCode -eq 0) -eq $Success) "$Name returned an unexpected exit code. See $Name.log."
    Check ($text.Contains("Agent mode: using experimental $Tool.") -eq $Dispatch) "$Name took the wrong route."
    $results.Add([pscustomobject]@{
        Name = $Name
        ExitCode = $result.ExitCode
        Buildx = $Dispatch -and $Tool -eq 'buildx'
        Testx = $Dispatch -and $Tool -eq 'testx'
        AotEnabled = $env:DOTNET_CLI_ENABLEAOT
    })
    return $result
}

function Get-SampleServers([string] $Workspace = $sample) {
    Get-CimInstance Win32_Process -Filter "Name = 'buildx-server.exe'" | Where-Object {
        $_.ExecutablePath -eq $serverHost -and (
            $_.CommandLine.Contains('--workspace "' + $Workspace + '" ') -or
            $_.CommandLine.Contains('--workspace ' + $Workspace + ' '))
    }
}

function Stop-SampleServer([switch] $ReportFailureOnly) {
    foreach ($workspace in @(
        @{ Project = $project; Directory = $sample },
        @{ Project = $testProject; Directory = $testSample }
    )) {
        if ((Test-Path -LiteralPath $buildx) -and (Test-Path -LiteralPath $workspace.Project)) {
            $owned = @(Get-SampleServers $workspace.Directory)
            if ($owned.Count -eq 0) { continue }
            $result = Invoke-Captured $buildx @($workspace.Project, '--stop-server') $workspace.Directory
            if ($result.ExitCode -ne 0) {
                $message = "Could not stop the sample server: $($result.StdErr)"
                if ($ReportFailureOnly) { Write-Warning $message }
                else { throw $message }
            }
        }
    }
}

function Stop-PrivateSdkServers {
    $sdkRoot = Join-Path $redist 'sdk'
    if ((Test-Path -LiteralPath $hostPath) -and (Test-Path -LiteralPath $sdkRoot)) {
        $previousHome = $env:DOTNET_CLI_HOME
        $env:DOTNET_CLI_HOME = Join-Path $stateDirectory 'home'
        try {
            foreach ($sdk in Get-ChildItem -LiteralPath $sdkRoot -Directory) {
                $cli = Join-Path $sdk.FullName 'dotnet.dll'
                if (Test-Path -LiteralPath $cli) {
                    $result = Invoke-Captured $hostPath @('exec', $cli, 'build-server', 'shutdown',
                        '--msbuild') $repositoryRoot
                    Write-Host $result.StdOut.TrimEnd()
                    Check ($result.ExitCode -eq 0) "Could not shut down the private SDK build servers: $($result.StdErr)"
                    # Avoid the combined CLI shutdown's additional scan of shared NuGet compiler toolsets.
                    $compiler = Join-Path $sdk.FullName 'Roslyn\bincore\VBCSCompiler.dll'
                    if (Test-Path -LiteralPath $compiler) {
                        $result = Invoke-Captured $hostPath @('exec', $compiler, '-shutdown') $repositoryRoot
                        Write-Host $result.StdOut.TrimEnd()
                        Check ($result.ExitCode -eq 0) "Could not shut down the private compiler: $($result.StdErr)"
                    }
                }
            }
        }
        finally { $env:DOTNET_CLI_HOME = $previousHome }
    }
}

Push-Location $repositoryRoot
try {
    New-Item -ItemType Directory -Path $stateDirectory -Force | Out-Null
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = '0'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_UI_LANGUAGE = 'en'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_AGENT_MODE = 'off'
    $env:DOTNET_ROLL_FORWARD_TO_PRERELEASE = '1'

    if ($Action -eq 'Setup') {
        . (Join-Path $repositoryRoot 'eng\common\tools.ps1')
        InitializeDotNetCli -install $true | Out-Null
        if ((Test-Path -LiteralPath $buildx) -or (Test-Path -LiteralPath $testx)) { Assert-PinnedTools -AllowMissing }
        Stop-SampleServer
        Stop-PrivateSdkServers
        Invoke-Checked (Join-Path $repositoryRoot 'build.cmd') @('-c', $Configuration, '-binaryLog',
            '-binaryLogName', 'AgentModeBuildx.binlog')
        foreach ($tool in @(
            @{ Id = 'Microsoft.DotNet.BuildX'; Package = $package },
            @{ Id = 'Microsoft.DotNet.TestX'; Package = $testxPackage }
        )) {
            if (Test-Path -LiteralPath $tool.Package) { continue }
            $installArguments = @('tool', 'install', $tool.Id, '--tool-path', $toolDirectory,
                '--add-source', $feed, '--version', "[$packageVersion]", '--no-cache')
            if ($Interactive) { $installArguments += '--interactive' }
            Invoke-Checked $bootstrap $installArguments
        }
        Assert-PinnedTools
        Invoke-Checked $bootstrap @('msbuild', 'src\Cli\dotnet\dotnet.csproj', '-t:UpdateXlf',
            "-p:Configuration=$Configuration", '-nologo', '-v:minimal')
        $rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
        $template = Get-ChildItem (Join-Path $repositoryRoot ".dotnet\packs\Microsoft.NETCore.App.Host.$rid") -Recurse -Filter apphost.exe |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        Check ($null -ne $template) "The bootstrap SDK apphost template for $rid is missing."
        Invoke-Checked $bootstrap @((Join-Path $PSScriptRoot 'CreatePackagedServerHost.cs'), '--',
            $packagedServer, $template.FullName, $serverDirectory, $bootstrap)
        Write-Host "Provisioned Microsoft.DotNet.BuildX and Microsoft.DotNet.TestX $packageVersion. Custom SDK: $hostPath"
        return
    }

    Check ((Test-Path -LiteralPath $package) -and (Test-Path -LiteralPath $hostPath) -and
        (Test-Path -LiteralPath $serverHost)) 'Run Setup successfully first.'
    Assert-PinnedTools
    $properties = Invoke-Captured $bootstrap @('msbuild', 'src\Cli\dotnet\dotnet.csproj',
        "-p:Configuration=$Configuration", '-getProperty:Version,SdkTargetFramework,MicrosoftNETTestSdkPackageVersion,MSTestVersion', '-nologo') $repositoryRoot
    Check ($properties.ExitCode -eq 0) "Could not evaluate SDK identity: $($properties.StdErr)"
    $identity = ($properties.StdOut | ConvertFrom-Json).Properties
    $sdkDirectory = Join-Path $redist "sdk\$($identity.Version)"
    Check (Test-Path -LiteralPath (Join-Path $sdkDirectory 'dotnet.dll')) 'The custom SDK layout is incomplete.'
    $bundledVersions = [xml][IO.File]::ReadAllText((Join-Path $sdkDirectory 'Microsoft.NETCoreSdk.BundledVersions.props'))
    $maximumVersion = $bundledVersions.GetElementsByTagName('NETCoreAppMaximumVersion').Item(0).InnerText
    Check ($maximumVersion -match '^\d+\.\d+$') 'Could not determine the consumer framework supported by this SDK.'
    $targetFramework = "net$maximumVersion"

    foreach ($name in @([Environment]::GetEnvironmentVariables().Keys)) {
        if ($name -like 'DOTNET_ROOT*') { [Environment]::SetEnvironmentVariable($name, $null) }
    }
    $env:DOTNET_ROOT = $redist
    $env:PATH = "$redist$([IO.Path]::PathSeparator)$toolDirectory$([IO.Path]::PathSeparator)$env:PATH"
    $env:DOTNET_ROLL_FORWARD_TO_PRERELEASE = '1'
    $env:BUILDX_SDK_PATH = $sdkDirectory
    $env:BUILDX_SERVER_EXE = $serverHost
    $env:BUILDX_CACHE_DIR = $cacheDirectory
    $env:DOTNET_AGENT_DISPATCH_BYPASS = $null
    $env:DOTNET_AGENT_MODE = $null
    $env:DOTNET_AGENT_BUILDX_PATH = $buildx
    $env:DOTNET_AGENT_TESTX_PATH = $testx
    $env:DOTNET_CLI_HOME = Join-Path $stateDirectory 'home'

    if ($Action -eq 'Stop') { Stop-SampleServer; Stop-PrivateSdkServers; return }
    if ($Action -eq 'Shell') {
        $shellDirectory = if ($WorkingDirectory) { [IO.Path]::GetFullPath($WorkingDirectory, $repositoryRoot) } else { $sample }
        Check (Test-Path -LiteralPath $shellDirectory -PathType Container) 'The shell working directory does not exist. Run Verify first for the default sample.'
        Push-Location $shellDirectory
        try {
            Write-Host "Process-scoped custom SDK shell. Run dotnet build or dotnet test; exit to restore the parent environment."
            & (Get-Process -Id $PID).Path -NoLogo -NoProfile -NoExit
        }
        finally { Pop-Location; Stop-SampleServer; Stop-PrivateSdkServers }
        return
    }

    # A previous structural-invalidation fallback must not replace the cold resident-engine proof.
    Stop-SampleServer
    if (Test-Path -LiteralPath $cacheDirectory) {
        Remove-Item -LiteralPath $cacheDirectory -Recurse -Force
    }
    New-Item -ItemType Directory -Path $sample -Force | Out-Null
    foreach ($name in @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props')) {
        '<Project />' | Set-Content -LiteralPath (Join-Path $sample $name)
    }
    '<configuration><packageSources><clear /></packageSources></configuration>' |
        Set-Content -LiteralPath (Join-Path $sample 'NuGet.Config')
    @{ sdk = @{ version = $identity.Version; paths = @('$host$'); rollForward = 'disable'; allowPrerelease = $true } } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $sample 'global.json')
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$targetFramework</TargetFramework>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <Target Name="RecordSelectedSdk" AfterTargets="Build">
    <WriteLinesToFile File="`$(IntermediateOutputPath)agent-sdk.txt" Lines="`$(MSBuildSDKsPath)|`$(NETCoreSdkVersion)" Overwrite="true" />
    <WriteLinesToFile File="`$(IntermediateOutputPath)agent-property.txt" Lines="`$(AgentModeProbe)" Overwrite="true" />
  </Target>
  <Target Name="VerifyLongPath" AfterTargets="Build" Condition="'`$(LongPathReference)' != ''">
    <ResolveAssemblyReference Assemblies="`$(LongPathReference)" SearchPaths="{RawFileName}" FindDependencies="false">
      <Output TaskParameter="ResolvedFiles" ItemName="_LongReference" />
    </ResolveAssemblyReference>
    <Error Condition="'@(_LongReference)' == ''" Text="Long assembly path was not resolved." />
    <Copy SourceFiles="@(_LongReference)" DestinationFiles="`$(OutDir)long-reference.dll" />
  </Target>
</Project>
"@ | Set-Content -LiteralPath $project
    $source = Join-Path $sample 'Program.cs'
    $output = Join-Path $sample "bin\Debug\$targetFramework\Sample.dll"
    New-Item -ItemType Directory -Path $testSample -Force | Out-Null
    foreach ($name in @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props')) {
        '<Project />' | Set-Content -LiteralPath (Join-Path $testSample $name)
    }
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'NuGet.config') -Destination (Join-Path $testSample 'NuGet.Config')
    @{ sdk = @{ version = $identity.Version; paths = @('$host$'); rollForward = 'disable'; allowPrerelease = $true }
        test = @{ runner = 'VSTest' } } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $testSample 'global.json')
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$targetFramework</TargetFramework>
    <IsTestProject>true</IsTestProject>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="$($identity.MicrosoftNETTestSdkPackageVersion)" />
    <PackageReference Include="MSTest.TestFramework" Version="$($identity.MSTestVersion)" />
    <PackageReference Include="MSTest.TestAdapter" Version="$($identity.MSTestVersion)" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $testProject
    @'
using Microsoft.VisualStudio.TestTools.UnitTesting;
[TestClass]
public sealed class AgentModeTests
{
    [TestMethod]
    public void ReadsExpectedValue() => Assert.AreEqual("expected", Probe.Value);
}
'@ | Set-Content -LiteralPath (Join-Path $testSample 'Tests.cs')
    $testSource = Join-Path $testSample 'Probe.cs'
    $passingTestSource = 'public static class Probe { public static string Value => "expected"; }'
    $passingTestSource | Set-Content -LiteralPath $testSource
    $testOutput = Join-Path $testSample "bin\Debug\$targetFramework\AgentMode.Tests.dll"
    $env:DOTNET_TEST_RUNNER = $null
    $agentVariables = [regex]::Matches(
        [IO.File]::ReadAllText((Join-Path $repositoryRoot 'src\Cli\dotnet\Telemetry\LLMEnvironmentDetectorForTelemetry.cs')),
        '"([A-Z][A-Z0-9_]+)"') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
    foreach ($name in $agentVariables) { [Environment]::SetEnvironmentVariable($name, $null) }
    $env:AI_AGENT = 'github_copilot_app_agent'
    @{ Status = 'running'; StartedUtc = [DateTime]::UtcNow.ToString('O') } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stateDirectory 'verification.json')
    $serverStopped = $false
    $serverPids = [Collections.Generic.List[int]]::new()
    $testServerPids = [Collections.Generic.List[int]]::new()

    try {
        Check (Test-Path -LiteralPath (Join-Path $sdkDirectory 'dotnet-aot.dll')) 'NativeAOT product artifact is missing.'
        foreach ($native in @('false', 'true')) {
            $env:DOTNET_CLI_ENABLEAOT = $native
            'System.Console.WriteLine("agent-buildx-initial");' | Set-Content -LiteralPath $source
            $initial = Run-Check "$native-initial" @('build') $true
            Check ($initial.StdOut.Contains('[server]')) 'The initial build did not use the real resident engine.'
            $before = Get-Item -LiteralPath $output
            $beforeTime = $before.LastWriteTimeUtc
            $beforeHash = (Get-FileHash -LiteralPath $output).Hash
            $null = Run-Check "$native-repeat" @('build') $true
            Check ((Get-FileHash -LiteralPath $output).Hash -eq $beforeHash) 'Repeated build changed the output.'
            Check ((Get-Item -LiteralPath $output).LastWriteTimeUtc -eq $beforeTime) 'Repeated build rewrote the assembly.'
            $run = Invoke-Captured $hostPath @($output) $sample
            Check (($run.ExitCode -eq 0) -and ($run.StdOut.Trim() -eq 'agent-buildx-initial')) 'The initial/repeated assembly produced incorrect output.'
            'System.Console.WriteLine("agent-buildx-edited");' | Set-Content -LiteralPath $source
            $edit = Run-Check "$native-edit" @('build', '-c', 'Debug', '--no-restore') $true
            Check ($edit.StdOut.Contains('[server]')) 'The edited build did not use the real resident engine.'
            $run = Invoke-Captured $hostPath @($output) $sample
            Check (($run.ExitCode -eq 0) -and ($run.StdOut.Trim() -eq 'agent-buildx-edited')) 'The edited assembly produced incorrect output.'
            $sdkProof = Get-Content -LiteralPath (Join-Path $sample "obj\Debug\$targetFramework\agent-sdk.txt") -Raw
            Check ($sdkProof.Contains($sdkDirectory) -and $sdkProof.Contains($identity.Version)) 'Buildx used a different SDK.'
            $servers = @(Get-SampleServers)
            Check ($servers.Count -eq 1) 'The real resident server could not be identified.'
            if ($serverPids.Count -gt 0) {
                Check ($servers[0].ProcessId -eq $serverPids[0]) 'The resident server was not reused.'
            }
            $serverPids.Add($servers[0].ProcessId)

            $testInitial = Run-Check "$native-test-initial" @('test', $testProject,
                '--logger', 'console;verbosity=normal') $true $true 'testx' $testSample
            Check ($testInitial.StdOut -match 'Passed:\s+1') 'The original VSTest runner did not execute the MSTest test.'
            $testHash = (Get-FileHash -LiteralPath $testOutput).Hash
            $testTime = (Get-Item -LiteralPath $testOutput).LastWriteTimeUtc
            $testRepeat = Run-Check "$native-test-repeat" @('test', $testProject, '--no-restore') $true $true 'testx' $testSample
            Check ($testRepeat.StdOut -match 'Passed:\s+1') 'The no-op build did not rerun the test.'
            Check (((Get-FileHash -LiteralPath $testOutput).Hash -eq $testHash) -and
                (Get-Item -LiteralPath $testOutput).LastWriteTimeUtc -eq $testTime) 'The repeated test build rewrote its assembly.'
            'public static class Probe { public static string Value => "changed"; }' | Set-Content -LiteralPath $testSource
            $testFailure = Run-Check "$native-test-edited-failure" @('test', $testProject, '--no-restore') $true $false 'testx' $testSample
            Check ($testFailure.StdOut -match 'Failed:\s+1') 'The edited test failure was not preserved.'
            Check ((Get-FileHash -LiteralPath $testOutput).Hash -ne $testHash) 'The edited test assembly was not rebuilt.'
            $passingTestSource | Set-Content -LiteralPath $testSource
            $testRecovery = Run-Check "$native-test-recovered" @('test', $testProject, '--no-restore',
                '--filter', 'FullyQualifiedName~ReadsExpectedValue') $true $true 'testx' $testSample
            Check ($testRecovery.StdOut -match 'Passed:\s+1') 'TestX did not preserve the runner filter or recover after an edit.'
            $testServers = @(Get-SampleServers $testSample)
            Check ($testServers.Count -eq 1) 'The TestX resident server could not be identified.'
            if ($testServerPids.Count -gt 0) {
                Check ($testServers[0].ProcessId -eq $testServerPids[0]) 'The TestX resident server was not reused.'
            }
            $testServerPids.Add($testServers[0].ProcessId)
            $testAlias = Run-Check "$native-test-alias" @('testx', $testProject, '--no-build') $false $true 'testx' $testSample
            Check ($testAlias.StdOut -match 'Passed:\s+1') 'The explicit TestX alias did not run the original runner.'
        }

        $null = Run-Check 'buildx-alias' @('buildx', $project, '--server', '--no-restore') $false
        @('build', 'Sample.csproj', '--no-restore') |
            Set-Content -LiteralPath (Join-Path $sample 'build.rsp')
        $null = Run-Check 'response-file' @('-d', '@build.rsp') $true
        $env:AI_AGENT = $null
        $env:CLAUDECODE = '1'
        $null = Run-Check 'shared-detector-claude' @('build', '--no-restore') $true
        foreach ($name in $agentVariables) { [Environment]::SetEnvironmentVariable($name, $null) }
        $null = Run-Check 'no-agent' @('build') $false
        $env:AI_AGENT = 'github_copilot_app_agent'
        $env:DOTNET_AGENT_MODE = 'off'
        $null = Run-Check 'disabled' @('build') $false
        $env:DOTNET_AGENT_MODE = $null
        $env:DOTNET_AGENT_BUILDX_PATH = $null
        $null = Run-Check 'resolved-buildx' @('build') $true
        $env:DOTNET_AGENT_BUILDX_PATH = $buildx
        $null = Run-Check 'supported-arguments' @('build', 'Sample.csproj', '-c', 'Release', '-f', $targetFramework,
            '-v', 'quiet', '--no-restore') $true
        $releaseSdk = Get-Content -LiteralPath (Join-Path $sample "obj\Release\$targetFramework\agent-sdk.txt") -Raw
        Check ($releaseSdk.Contains($sdkDirectory) -and $releaseSdk.Contains($identity.Version)) 'Native typed options did not select the expected Release/framework/SDK output.'
        $null = Run-Check 'configuration-with-spaces' @('build', '-c', 'Release with spaces', '-f', $targetFramework,
            '--no-restore') $true
        $run = Invoke-Captured $hostPath @((Join-Path $sample "bin\Release with spaces\$targetFramework\Sample.dll")) $sample
        Check (($run.ExitCode -eq 0) -and ($run.StdOut.Trim() -eq 'agent-buildx-edited')) 'The native configuration value with spaces produced incorrect output.'
        $propertyFallback = Run-Check 'property-override' @('build', 'Sample.csproj', '-c', 'Release', '-f', $targetFramework,
            '--no-restore', '-p:AgentModeProbe=hello world') $false
        Check ($propertyFallback.StdErr.Contains('buildx skipped due to MSBuild property override')) 'The explicit-property fallback notice was not emitted.'
        Check ($propertyFallback.StdErr.Contains('(msbuild-property-override)')) 'The stable property-override reason code was not emitted.'
        $propertyProof = Get-Content -LiteralPath (Join-Path $sample "obj\Release\$targetFramework\agent-property.txt") -Raw
        Check ($propertyProof.Trim() -eq 'hello world') 'The stock fallback lost the explicit property value.'
        $query = Run-Check 'property-query' @('build', '-getProperty:TargetFramework') $false
        Check ($query.StdOut.Trim() -eq $targetFramework) 'The property-query output was polluted.'
        $null = Run-Check 'rebuild' @('build', '--no-incremental') $true
        $null = Run-Check 'logo-and-aliases' @('build', '--nologo', '--configuration=Debug', "-f:$targetFramework",
            '-v:minimal', '--no-restore') $true
        $null = Run-Check 'native-repeat-verbosity' @('build', '--configuration=Debug',
            "--framework=$targetFramework", '-v:normal', '--verbosity=quiet', '--no-logo', '--no-restore') $true
        $null = Run-Check 'duplicate-configuration' @('build', '-c:Release', '--configuration=Debug') $false $false
        $nativeConfiguration = Invoke-Captured $buildx @($project, '-c:Release', '--configuration=Debug',
            "--framework=$targetFramework", '-v:q', '--no-restore') $sample
        Check ($nativeConfiguration.ExitCode -eq 0) 'The renamed package rejected repeated native configuration options.'
        $nativeClient = Invoke-Captured $buildx @($project, '--no-dependencies', '--no-restore', '-v:q', '/nologo') $sample
        ($nativeClient.StdOut + $nativeClient.StdErr) | Set-Content -LiteralPath (Join-Path $stateDirectory 'native-no-dependencies.log')
        Check ($nativeClient.ExitCode -eq 0) 'The renamed package rejected its native no-dependencies option.'
        $nativeForce = Invoke-Captured $buildx @($project, '--force') $sample
        Check ($nativeForce.ExitCode -eq 2) 'The renamed package did not reject the forced-restore/rebuild collision.'
        $nativeVerbosity = Invoke-Captured $buildx @($project, '-v:invalid') $sample
        Check ($nativeVerbosity.ExitCode -eq 2) 'The renamed package did not reject invalid native verbosity.'
        $fallback = Run-Check 'no-dependencies' @('build', '--no-dependencies', '--no-restore') $false
        Check ($fallback.StdErr.Contains('Agent mode: using the stock SDK (unsupported-option:no-dependencies).')) 'The default console fallback notice was not emitted.'
        $null = Run-Check 'force-restore' @('build', '--force') $false
        $null = Run-Check 'custom-target' @('build', '/t:Build', '--no-restore') $false
        $null = Run-Check 'dependency-property' @('build', '/p:BuildProjectReferences=false', '--no-restore') $false
        $diagnostic = Run-Check 'verbose-command' @('build', '-v:diag', '--nologo', '--no-restore') $true
        Check ($diagnostic.StdErr.Contains('Agent mode buildx command:')) 'The detailed command diagnostic was not emitted.'
        $fallbackDiagnostic = Run-Check 'verbose-fallback' @('build', '--no-dependencies', '-v:detailed', '--no-restore') $false
        Check ($fallbackDiagnostic.StdErr.Contains('unsupported-option:no-dependencies')) 'The fallback reason was not emitted.'
        $null = Run-Check 'relative-output' @('build', '-o', '..\compat-output', '--no-restore') $false
        Check (Test-Path -LiteralPath (Join-Path $stateDirectory 'compat-output\Sample.dll')) 'The stock output-path fallback did not produce the requested assembly.'
        $null = Run-Check 'artifacts-path' @('build', '--artifacts-path', '..\compat-artifacts') $false
        Check (@(Get-ChildItem (Join-Path $stateDirectory 'compat-artifacts\bin') -Recurse -Filter Sample.dll).Count -gt 0) 'The stock artifacts-path fallback did not produce the requested assembly.'
        $null = Run-Check 'invalid-verbosity' @('build', '--verbosity', 'invalid') $false $false
        $env:DOTNET_AGENT_BUILDX_PATH = Join-Path $stateDirectory 'missing.exe'
        $null = Run-Check 'invalid-tool-path' @('build') $false $false
        $env:DOTNET_AGENT_BUILDX_PATH = $buildx
        'this is not valid C#;' | Set-Content -LiteralPath $source
        $null = Run-Check 'compiler-failure' @('build') $true $false
        'System.Console.WriteLine("agent-buildx-edited");' | Set-Content -LiteralPath $source
        $null = Run-Check 'recovered-build' @('build') $true
        $longDirectory = Join-Path $stateDirectory ('long-path\' + ('a' * 100) + '\' + ('b' * 100))
        New-Item -ItemType Directory -Path $longDirectory -Force | Out-Null
        $longReference = Join-Path $longDirectory 'LongReference.dll'
        Check ($longReference.Length -gt 260) 'The long-path probe must exceed MAX_PATH.'
        Copy-Item -LiteralPath (Join-Path $packagedServer 'buildx-server.dll') -Destination $longReference -Force
        $null = Run-Check 'long-path-reference' @('build', "-p:LongPathReference=$longReference") $false
        # Qualify the generated launcher separately; the SDK intentionally declines raw property overrides.
        $serverProbe = Invoke-Captured $buildx @($project, '--server', "-p:LongPathReference=$longReference") $sample
        ($serverProbe.StdOut + $serverProbe.StdErr) | Set-Content -LiteralPath (Join-Path $stateDirectory 'packaged-server-long-path.log')
        Check (($serverProbe.ExitCode -eq 0) -and $serverProbe.StdOut.Contains('[server]')) 'The direct packaged-server long-path probe failed.'
        $copiedReference = Join-Path $sample "bin\Debug\$targetFramework\long-reference.dll"
        Check ((Get-FileHash -LiteralPath $longReference).Hash -eq (Get-FileHash -LiteralPath $copiedReference).Hash) 'Long-path assembly resolution/copy changed its bytes.'
        Stop-SampleServer
        Check (@(Get-SampleServers).Count -eq 0) 'The sample server did not exit.'
        Check (@(Get-SampleServers $testSample).Count -eq 0) 'The TestX sample server did not exit.'
        Stop-PrivateSdkServers
        $serverStopped = $true

        [pscustomobject]@{
            Status = 'passed'
            CompletedUtc = [DateTime]::UtcNow.ToString('O')
            Package = 'Microsoft.DotNet.BuildX'
            PackageVersion = $packageVersion
            PackageSourceCommit = '24b485eaf29995a4415288e2b69f7364e35258be'
            PackageSha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
            TestxPackage = 'Microsoft.DotNet.TestX'
            TestxPackageSha256 = (Get-FileHash -LiteralPath $testxPackage -Algorithm SHA256).Hash
            ServerHost = $serverHost
            ServerHostSha256 = (Get-FileHash -LiteralPath $serverHost -Algorithm SHA256).Hash
            ServerProcessIds = @($serverPids | Select-Object -Unique)
            TestxServerProcessIds = @($testServerPids | Select-Object -Unique)
            LongPathReferenceLength = $longReference.Length
            ServerPayload = @(Get-ChildItem -LiteralPath $packagedServer -File | ForEach-Object {
                $copy = Join-Path $serverDirectory $_.Name
                $originalHash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
                Check ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -eq $originalHash) "Server payload changed: $($_.Name)"
                @{ File = $_.Name; Sha256 = $originalHash }
            })
            SdkVersion = $identity.Version
            SdkDirectory = $sdkDirectory
            TargetFramework = $targetFramework
            SdkTargetFramework = $identity.SdkTargetFramework
            TelemetryOptOut = $env:DOTNET_CLI_TELEMETRY_OPTOUT
            Checks = $results
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stateDirectory 'verification.json')
        Write-Host "Passed $($results.Count) real-package/control checks. Evidence: $stateDirectory\verification.json"
    }
    finally {
        'System.Console.WriteLine("agent-buildx-edited");' | Set-Content -LiteralPath $source
        $passingTestSource | Set-Content -LiteralPath $testSource
        if (-not $serverStopped) {
            Stop-SampleServer -ReportFailureOnly
            Stop-PrivateSdkServers
        }
    }
}
finally {
    Pop-Location
    foreach ($name in @([Environment]::GetEnvironmentVariables().Keys)) {
        if (-not $savedEnvironment.Contains($name)) { [Environment]::SetEnvironmentVariable($name, $null) }
    }
    foreach ($entry in $savedEnvironment.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
}
