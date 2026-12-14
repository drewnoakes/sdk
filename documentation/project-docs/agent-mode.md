# .NET Agent Mode

Agent Mode lets the .NET SDK apply toolchain improvements when it detects an agent
session, without requiring the agent to learn replacement commands.

BuildX and TestX are integrations in this prototype, not the definition of Agent Mode.
Additional toolchain improvements can be integrated over time. The goal is a faster
agent development loop while preserving normal SDK selection, correct outputs,
diagnostics, failure behavior, and an explicit opt-out.

## BuildX integration

Ordinary `dotnet build` and qualified VSTest `dotnet test` invocations can use the
experimental BuildX/TestX tools inside an agent session.
For each verb, the SDK first resolves `dotnet-buildx` or `dotnet-testx` using the
normal installed-tool/PATH policy (including `.config/dotnet-tools.json` local tool
manifests). If no tool resolves — or if a manifest-pinned alias has not been restored
yet — it invokes the shared `dnx` handler in-process to acquire `Microsoft.DotNet.BuildX`
or `Microsoft.DotNet.TestX` from the caller's `NuGet.Config` (falling back to the stock
SDK if acquisition fails). Eligible detected-agent builds and VSTest runs may therefore
acquire a missing tool automatically.
The pinned internal-package setup below remains a reproducible evaluation option by
installing the verified shims into a private tools directory prepended to `PATH`.

This integration is rebased onto upstream `main` at
`b30a646cb33f3f2699335778e9edf23ef27f461c`. Compare against `upstream/main`, not an
older fork's `origin/main`. The original prototype baseline was
`c70b3856e7948678daa3950ec5517759754bf47c`; earlier qualification results must retain
their original SDK/package identities rather than being presented as new-baseline runs.

### Explicit tool aliases

`dotnet buildx` and `dotnet testx` first use normal installed-tool and PATH command
resolution. If no command resolves, the SDK invokes the shared `dnx` handler in-process
to acquire and run `Microsoft.DotNet.BuildX` or `Microsoft.DotNet.TestX`, allowing
prerelease versions. Package sources, authentication, and source mapping come from the
normal `NuGet.Config` hierarchy; the aliases do not select a feed or pin a version.
Arguments after the alias are forwarded to the tool, including runner arguments after
`--`. The SDK expands response files before either installed-tool execution or package
acquisition. Acquisition errors and tool exit codes are returned without retrying the command.
These explicit aliases work independently of `DOTNET_AGENT_MODE`.
One-shot execution first selects a complete cached tool satisfying the requested
NuGet version range, including its required RID-specific payload. An exact cached
version requires no feed lookup. For floating or non-exact requests, a cached tool
permits an opportunistic feed update check with a **100 ms** default cancellation
budget. A newer version found in time is acquired normally; an unavailable feed or
expired probe keeps the compatible cached tool. Stable/prerelease and range selection
use the same NuGet matching rules as feed resolution.

`DNX_FEED_TIMEOUT_MILLISECONDS` can set a positive probe budget; invalid values use
100 ms. This bounds only the cached tool's update check, not a cold acquisition or
the download of a newly discovered version. `--no-cache` bypasses cached-version
selection and requires normal feed resolution. Configuration errors and caller
cancellation are not silently treated as offline success. New acquisitions continue to
use normal NuGet configuration, authentication, and source mapping.

For transparent Agent Mode routing, an acquisition failure instead prints the cause,
the stable `tool-acquisition-failed` reason, and recovery guidance, then invokes the
original built-in command. Its exit code is preserved. Cancellation and failures
after a tool starts do not trigger this fallback. No process-global redirect state is
used to carry the fallback.

#### Per-repository version pinning

Because normal installed-tool resolution (`DefaultCommandResolverPolicy`) checks
[`LocalToolsCommandResolver`](../../src/Cli/dotnet/CommandFactory/CommandResolution/LocalToolsCommandResolver.cs)
before `PATH` and before one-shot `dnx` acquisition, a repository can pin a known-good
version of `Microsoft.DotNet.BuildX` or `Microsoft.DotNet.TestX` in a standard
`.config/dotnet-tools.json` local tool manifest (for example, as an escape hatch if a
newer feed release regresses). Both explicit aliases (`dotnet buildx` / `dotnet testx`)
and transparent Agent Mode routing pick up the manifest's pinned version instead of
floating to the latest feed package.

- **Auto-restore on fresh checkouts:** If the pinned BuildX/TestX package has not been
  restored yet (for example in a fresh clone or worktree), `Program.ExecuteExternalCommand`
  hands the unrestored pin to [`ToolExecuteCommand`](../../src/Cli/dotnet/Commands/Tool/Execute/ToolExecuteCommand.cs),
  which restores that exact manifest version automatically, caches it for subsequent
  invocations, and runs it — no manual `dotnet tool restore` is required. If manifest
  restore fails during transparent Agent Mode routing, the CLI reports
  `tool-acquisition-failed` and falls back to the stock SDK command rather than failing
  `dotnet build` or `dotnet test`.
- **Pins a version, does not disable Agent Mode:** `.config/dotnet-tools.json` is
  strictly for .NET tool package versions; disabling Agent Mode itself still uses
  `DOTNET_AGENT_MODE=off`. Repo-level Agent Mode policy and per-optimization switches
  are tracked separately under
  [per-repository configuration](#per-repository-configuration-configagent-modejson).

### Components and invocation paths

The SDK decides whether to redirect a build; the BuildX client decides what needs
building; and the resident BuildX server hosts MSBuild from the selected SDK.
The BuildX client and server are separate from the SDK and come from the pinned
tool package.

| Component | Function | Invoked by |
| --- | --- | --- |
| Custom SDK CLI | Detects agent context, checks eligibility, and selects stock or accelerated execution. | The ordinary `dotnet` host after SDK selection; NativeAOT build handling retains its managed fallback. |
| Packaged `dotnet-buildx` client | Makes incremental-build decisions and orchestrates work. | The [SDK dispatcher](../../src/Cli/dotnet/AgentModeBuildxDispatcher.cs), with translated arguments and the selected SDK/host context. |
| Packaged `dotnet-testx` client | Uses BuildX for test preparation, then runs the selected test runner. | The same dispatcher for qualified VSTest invocations; MTP remains stock. |
| Generated `buildx-server.exe` launcher | Starts the unchanged managed server using the Windows launch workaround described below. | The BuildX client, through `BUILDX_SERVER_EXE`, when a resident server needs starting. |
| Packaged `buildx-server.dll` | Hosts MSBuild from the selected SDK and reuses its evaluation/build state across requests. | The launcher at startup; subsequent build requests arrive from the client over a local named pipe. |

The relevant flows are:

1. **Provisioning:** [Prototype.ps1](../../.agents/skills/agent-mode-buildx/scripts/Prototype.ps1)
   builds the custom SDK and installs the pinned tools.
   [CreatePackagedServerHost.cs](../../.agents/skills/agent-mode-buildx/scripts/CreatePackagedServerHost.cs)
   copies the package's server files and generates the launcher from the bootstrap
   SDK's apphost template. This is an ordinary managed application launch, not another
   SDK entry point.
2. **Accelerated build:** `dotnet build` reaches the SDK dispatcher, which starts the
   packaged client with `--server`. The client connects to an existing compatible
   workspace server or starts the launcher with pipe/workspace/SDK arguments. The
   dispatcher supplies `BUILDX_SDK_PATH`; the client forwards it as `--sdk`, and the
   server registers that SDK's MSBuild. Build requests, diagnostics, and results pass
   over the named pipe. The client returns an exit code to the SDK, which returns it
   to the caller without replaying the operation through another engine.
3. **No-op and stock paths:** an up-to-date client can return without compiling or
   starting a server. Unsupported SDK invocations or disabled Agent Mode
   stay with the SDK handler and do not launch this client or server. The package also
   owns its own decisions to spawn ordinary SDK operations; nested SDK invocations
   inherit the dispatch bypass to prevent recursion.
4. **Shutdown:** the prototype's `Stop` action asks the client to stop this sample's
   server through its pipe and checks that it exits. It separately shuts down the
   private SDK's MSBuild worker/compiler servers; those are not the BuildX server.
   Without an explicit stop, the BuildX server has its own idle timeout.

The original integration's source references describe [client startup and IPC][fastbuild-client],
[server SDK registration][fastbuild-server], and
[resident MSBuild state and lifetime][fastbuild-loop] at the earlier
`9f741fb41067df8677ef4ab2856558ba057f2e0b` revision. The current paired package
revision and payload checks are recorded below. The SDK borrows the apphost
template for this local workaround; ownership of the resident server remains with
BuildX.

### Setup, run, and cleanup

Use a local checkout of the .NET SDK repository (`dotnet/sdk`) on Windows, PowerShell 7, the
[SDK build prerequisites](developer-guide.md#prerequisites), and existing authorized
Azure Artifacts access to the `dotnet-core-internal-tooling` feed. Never put tokens in
scripts, command lines, or checked-in NuGet configuration.
A regular clone or a Git worktree is suitable; using a worktree is not required.

From the repository root:

```powershell
$prototype = '.agents\skills\agent-mode-buildx\scripts\Prototype.ps1'
pwsh -NoProfile -File $prototype Setup
pwsh -NoProfile -File $prototype Verify
pwsh -NoProfile -File $prototype Shell
# In the new shell, inside the isolated sample:
dotnet --version
dotnet build
exit
# Back in the original shell:
pwsh -NoProfile -File $prototype Stop
```

`Setup` installs exactly **Microsoft.DotNet.BuildX and Microsoft.DotNet.TestX
11.13.95-preview** from
`https://devdiv.pkgs.visualstudio.com/_packaging/dotnet-core-internal-tooling/nuget/v3/index.json`
into `artifacts\agent-mode\tools`. Add `-Interactive` if the existing credential provider
requires sign-in. It uses the bootstrap SDK pinned by `global.json` and runs
`build.cmd -c Release`, producing `artifacts\bin\redist\Release\dotnet`.
Use `-Configuration Debug` consistently for a Debug environment. Do not copy a different
experiment's SDK or loose accelerator binaries into this layout.

The checked-in `Prototype.ps1` pins this isolated `--tool-path` installation to
`--version [11.13.95-preview]`, with these package SHA-256 hashes:

| Package | SHA-256 |
| --- | --- |
| Microsoft.DotNet.BuildX | `1943AC8A7FE8B8BE7D41A0334A39600C5742890FD2E37F222079B8ECD76D5ABF` |
| Microsoft.DotNet.TestX | `E259187D3875C4CEAE5899FACA982B8EA1B239536194E1D5200BBCD938BB16E0` |

It never runs `tool update` or selects the latest version. Setup and subsequent actions
check each installed tool's reported version and package hash, failing on drift rather
than silently accepting or updating it. The two packages' server payloads must be
byte-identical so the profile does not mix a newer TestX client with an older server.
Upgrading requires an explicit edit to the checked-in pins followed by real-package
verification. This does not pin the SDK's general one-shot aliases, which use normal
NuGet version resolution. The repository-wide tool
manifest is not used for this private installation.

The setup also creates a native apphost for the **unchanged packaged server DLLs** under
`artifacts\agent-mode\build-server\11.13.95-preview`, using the bootstrap SDK's apphost
template and `Microsoft.NET.HostModel`. This versioned directory contains only the
BuildX server bundle, not all Agent Mode tooling: the generated `buildx-server.exe`,
packaged `buildx-server.dll`, runtime/dependency metadata, and
`Microsoft.Build.Locator.dll`. The launcher starts the managed server; it does not
make the server itself NativeAOT-compiled.

Verification and the child shell explicitly set
`BUILDX_SERVER_EXE` to that launcher. This retains the local provisioning **mitigation**
for Windows handle inheritance found with the earlier package: its managed-sidecar
launch redirected its three standard streams, but an additional captured caller pipe could survive in the
resident process and prevent EOF after the build client exits. The native apphost uses
BuildX's existing Windows shell-detached launch instead. No accelerator source or
packaged DLL is rebuilt, and verification records their matching SHA-256 hashes.
The launcher copies the SDK muxer's Win32 resources, including its `longPathAware`
manifest, rather than using the bare apphost template's manifest. Verification also
resolves and copies an assembly from a path longer than 260 characters through the
resident server, and observes the same actual server PID across entry modes.

The upstream correction belongs in BuildX's managed-server launch/qualification:
ensure that no caller capture handles survive daemon creation, not merely that the
three standard streams are replaced. An absolute-host shell-detached launch or a
RID-specific packaged apphost needs upstream qualification. The local launcher is not
that shipping fix. `--no-server` is another supported mitigation but loses the resident
MSBuild benefit; it is deliberately not used by this prototype.
The [original launcher source][fastbuild-client] shows the managed versus native/apphost
launch branches at the earlier source revision. Current paired-package verification
qualifies the mitigated path, not the unmodified managed-sidecar launch.

`Verify` creates a self-contained build sample under `artifacts\agent-mode\sample`, with
`global.json` pinned to the built SDK and repository build imports isolated. It checks
real initial/repeated/edited builds, output execution, SDK identity, both CLI entry modes,
another telemetry-recognized agent, telemetry opt-out, stock controls, and failures.
It also creates `artifacts\agent-mode\test-sample`, selecting VSTest explicitly and
using this repository's evaluated MSTest/test-SDK package versions. The TestX checks
require an actual passing test, no-op rerun without rewriting the assembly, an edited
test failure, recovery with a runner filter, explicit aliases, and resident-server reuse
through both entry modes. MTP remains outside transparent TestX routing.
Each verification resets only its private `artifacts\agent-mode\cache` so the initial
build is a cold resident-engine check, independent of previous demo/cache state.
It retains command logs and exact SDK/package identity in
`artifacts\agent-mode\verification.json`, then stops both samples' resident servers.
The sample's framework comes from the built SDK's bundled consumer-version metadata,
not the repository's internal assembly TFM. `verification.json` records both values
for the SDK actually qualified.
SDK regression tests are under `AgentModeBuildxTests`, `AgentModeTestxTests`, and
`ToolCommandAliasesTests`; run them through the
[run-tests workflow](../../.agents/skills/run-tests/SKILL.md).

`Shell` changes only a child process's environment. Exit it to undo the configuration.
Agent detection is still required there; a human can set `DOTNET_AGENT_MODE=on` in
that child shell for an explicit local opt-in.
`Stop` addresses both sample workspaces' BuildX servers and uses the private SDK's
MSBuild shutdown command plus its exact compiler DLL's `-shutdown` entry point.
It does not enumerate compiler toolsets in the shared NuGet cache. `Setup` also shuts
those down before rebuilding, avoiding Windows file locks on the redist. No global
process-name termination is used. No user PATH, global tool install, shared SDK
installation, or credential configuration is changed. Normal restore may
populate NuGet caches. Generated tools, sample, home, and logs are under
`artifacts\agent-mode`; remove only those specific
subdirectories/files when their evidence is no longer needed.

For a noninteractive agent tool call, use a new process so environment changes cannot
leak into the parent shell:

```powershell
pwsh -NoProfile -Command {
  $repo = (Get-Location).Path
  $env:PATH = "$repo\artifacts\bin\redist\Release\dotnet;$repo\artifacts\agent-mode\tools;$env:PATH"
  $env:BUILDX_SERVER_EXE = "$repo\artifacts\agent-mode\build-server\11.13.95-preview\buildx-server.exe"
  $env:BUILDX_CACHE_DIR = "$repo\artifacts\agent-mode\cache"
  $env:DOTNET_AGENT_MODE = 'auto'
  $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
  $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = '0'
  $env:DOTNET_CLI_HOME = "$repo\artifacts\agent-mode\home"
  Set-Location "$repo\artifacts\agent-mode\sample"
  dotnet build
  exit $LASTEXITCODE
}
```

After `Stop`, optional file cleanup is confined to these generated directories; keep
the adjacent verification/log files if they are still useful:

```powershell
Remove-Item -LiteralPath artifacts\agent-mode\tools, artifacts\agent-mode\build-server,
  artifacts\agent-mode\sample, artifacts\agent-mode\test-sample, artifacts\agent-mode\home, artifacts\agent-mode\cache,
  artifacts\agent-mode\compat-output, artifacts\agent-mode\compat-artifacts,
  artifacts\agent-mode\long-path -Recurse -Force
```

### Updating the pinned BuildX package

Treat a version change as an explicit compatibility update, not routine demo setup.
A newer feed version is a candidate, not automatically a supported version.

**Current integration decision:** keep the custom SDK targeting the published,
hash-pinned `Microsoft.DotNet.BuildX`/`Microsoft.DotNet.TestX 11.13.95-preview` pair.
Do not substitute a locally built tool into XiaoYun's evaluation environment.
The [native-CLI qualification checklist](#native-cli-package-migration)
below records the migration and the checks required for subsequent updates.

1. **Discover without updating.** Query the authorized feed, including prereleases:

   ```powershell
   $feed = 'https://devdiv.pkgs.visualstudio.com/_packaging/dotnet-core-internal-tooling/nuget/v3/index.json'
   .\.dotnet\dotnet.exe package search Microsoft.DotNet.BuildX --source $feed --prerelease --exact-match --format json
   .\.dotnet\dotnet.exe package search Microsoft.DotNet.TestX --source $feed --prerelease --exact-match --format json
   ```

2. **Inspect an isolated candidate.** Deliberately choose an exact version from that
   result. The example below uses the current pin; change it only when evaluating a
   different release. Use an empty candidate directory, leaving the working demo alone:

   ```powershell
   $candidateVersion = '11.13.95-preview'
   $candidateDirectory = Join-Path (Get-Location) "artifacts\agent-mode\candidates\$candidateVersion"
   if (Test-Path -LiteralPath $candidateDirectory) {
     throw 'Choose an empty candidate directory; do not overwrite a previous qualification.'
   }
   .\.dotnet\dotnet.exe tool install Microsoft.DotNet.BuildX --tool-path $candidateDirectory `
     --source $feed --version "[$candidateVersion]" --no-cache
   if ($LASTEXITCODE -ne 0) { throw 'Candidate package acquisition failed.' }
   .\.dotnet\dotnet.exe tool list --tool-path $candidateDirectory --format json
   $candidatePackage = Join-Path $candidateDirectory ".store\microsoft.dotnet.buildx\$candidateVersion\microsoft.dotnet.buildx\$candidateVersion\microsoft.dotnet.buildx.$candidateVersion.nupkg"
   Get-FileHash -LiteralPath $candidatePackage -Algorithm SHA256
   & (Join-Path $candidateDirectory 'dotnet-buildx.exe') --help
   ```

   Use the existing credential provider (`--interactive` if needed), never an embedded
   token. Inspect the package's source/release changes, tool command, runtime requirement,
   supported arguments, and server payload layout. In particular, this prototype assumes
   `dotnet-buildx` and `tools\net10.0\any\server`; a renamed command or changed layout
   requires corresponding implementation changes, not just new version/hash values.
   Repeat acquisition and hash inspection for `Microsoft.DotNet.TestX`, and compare
   every server payload file byte-for-byte before sharing `BUILDX_SERVER_EXE`.
   Reassess whether the Windows server-launch workaround is still necessary.

3. **Preserve rollback, then update the pins.** Before editing, run the existing
   `Prototype.ps1 Stop` with the old pins. Save both old pin values and the last
   successful verification/logs, then move
   `artifacts\agent-mode\tools` to a clearly named, unused backup directory. Retain the
   old version's `build-server` directory. Update `$packageVersion`, `$packageSha256`,
   and `$testxPackageSha256`
   in [Prototype.ps1](../../.agents/skills/agent-mode-buildx/scripts/Prototype.ps1) to the
   candidate's exact version and acquired SHA-256. Update this guide and the
   [skill](../../.agents/skills/agent-mode-buildx/SKILL.md), including versioned example
   paths. Setup intentionally rejects an installed tool that does not match the pins.
   Keep renamed packages in separate installations too: the new settings do not address
   an old FastBuild server, so stop it using the old script before switching versions.

4. **Provision and qualify before a demo.** Run `Setup` to install the new exact pin and
   regenerate its server launcher, then `Verify` to exercise the real package. Require
   the actual resident engine, repeated/edited outputs, selected SDK, supported argument
   mapping, stock controls, failure propagation, capture completion, and cleanup to pass.
   Run affected SDK regression tests through the
   [run-tests workflow](../../.agents/skills/run-tests/SKILL.md), especially
   `AgentModeBuildxTests`, `AgentModeTestxTests`, and `ToolCommandAliasesTests` when invocation or routing changes. Retain the new
   `verification.json` and logs with their version, hash, architecture, and server
   identity. Qualify on every platform that will be used for the demo.

5. **Roll back if qualification fails.** Stop the candidate while its pins are still
   active, move its tool installation aside, restore the previous version/hash values
   and documentation, and move the saved working tool directory back to
   `artifacts\agent-mode\tools`. The versioned old launcher remains available. Re-run
   `Verify` before using the restored demo; do not accept a failing candidate merely
   because it is the newest package.

### Native CLI package migration

The paired profile consumes `Microsoft.DotNet.BuildX` and `Microsoft.DotNet.TestX
11.13.95-preview`, whose package metadata records source commit
`24b485eaf29995a4415288e2b69f7364e35258be`. The earlier BuildX-only profile used
`11.11.34-preview` after [the CLI compatibility change](https://devdiv.visualstudio.com/DevDiv/_git/vs-green/pullrequest/799658),
replacing `Microsoft.FastBuild 11.9.10-preview`. The command, server files, and
environment prefix remain `dotnet-buildx`, `buildx-server`, and `BUILDX_*`;
old `FASTBUILD_*` settings are not this profile's configuration contract.

[TryGetBuildxArguments](../../src/Cli/dotnet/AgentModeBuildxDispatcher.cs) now forwards
allowlisted configuration/framework aliases, verbosity spellings, and no-logo switches.
Direct invocations retain their spellings; response files use the SDK's normalized
tokens. It no longer synthesizes `-p:` transport for typed options or parses
and re-emits verbosity values. `--no-incremental` remains unchanged.

Keep the complete-argument eligibility check, response-file expansion and validation,
target discovery, selected SDK/host context, recursion bypass, console notices, and
stock fallback semantics. **Do not remove the generic-property or output/artifacts
fallbacks simply because the new parser accepts more spellings.** Explicit targets,
forced restore, and environment-sensitive cases need their own semantic support.
Native no-dependencies support may itself use a stock build; its presence is not an
acceleration benefit and does not require adding an extra client hop in this SDK.

Repeat these qualification checks for any subsequent package migration:

- [ ] Record the exact published package version/hash and evidence that it contains
  the reviewed native changes; do not infer compatibility from a version number alone.
- [ ] Use the real candidate to prove Release configuration and framework selection
  across cold, no-op, and edited builds with correct output, selected SDK, and actual
  server reuse. Cover separated/attached spellings, values with spaces, repeated
  options/precedence, verbosity errors, and no-logo behavior.
- [ ] Update adapter tests and run the [focused SDK workflow](../../.agents/skills/run-tests/SKILL.md)
  plus the real-package verifier through managed and NativeAOT-enabled entry modes.
  Preserve errors, exit codes, cancellation, and pre-launch stock fallbacks.
- [ ] Update the version/hash pins, compatibility matrix, and skill together, retaining
  the prior installation/evidence for rollback. Keep the Windows launcher workaround
  unless capture-EOF, server reuse, and long-path qualification independently prove
  it unnecessary.

### Routing contract

The [dispatcher](../../src/Cli/dotnet/AgentModeBuildxDispatcher.cs) runs at the
[managed invocation boundary](../../src/Cli/dotnet/CommandInvocation.cs).
NativeAOT keeps its existing
[managed fallback](../../src/Cli/dotnet/Parser.cs) for `dotnet build` and project-based
`dotnet test` (while build-free MTP remains native), and links
[`ToolCommandAliases`](../../src/Cli/dotnet/Commands/Tool/Execute/ToolCommandAliases.cs)
into the native closure so explicit `dotnet buildx` and `dotnet testx` aliases also
defer to managed execution (see
[NativeAOT design](../../src/Cli/dotnet-aot/DESIGN.md)). No accelerator implementation
or new package dependencies are added to the native closure.
Running SDK-side Agent Mode dispatch directly in the native CLI is
[tracked as follow-up work](#nativeaot-sdk-side-agent-mode-dispatch).

| Process-scoped setting | Effect |
| --- | --- |
| `DOTNET_AGENT_MODE` unset / `auto` | Route eligible builds and qualified VSTest runs when the [existing telemetry detector](../../src/Cli/dotnet/Telemetry/LLMEnvironmentDetectorForTelemetry.cs) detects an agent, acquiring the tool if needed. Telemetry upload need not be enabled. |
| `DOTNET_AGENT_MODE=on` | Explicit local opt-in, even without a detected agent. Boolean `true` / `1` also work. |
| `DOTNET_AGENT_MODE=off` | Stock SDK behavior. Boolean `false` / `0` also work. |
| `__DOTNET_AGENT_DISPATCH_BYPASS=1` | **Internal recursion guard (not user-facing):** set by the SDK on launched BuildX/TestX child processes to force stock behavior in nested SDK invocations; overrides mode validation. |

For a different consumer, prepend the custom redist to **that process's** PATH. To use
the pinned evaluation profile rather than on-demand `dnx` acquisition, also prepend
`artifacts\agent-mode\tools` to that process's `PATH` and set the scoped
`BUILDX_SERVER_EXE` launcher override.
Preserve normal `global.json` selection: an older pinned SDK
will not gain this behavior just because another SDK is on PATH. Do not modify the
consumer's SDK policy without permission.

Supported forms are an existing explicit `.csproj`, `.vbproj`, `.sln`, `.slnx`, or
`.slnf`, or an unambiguous default/directory target resolved by the SDK's existing
project/solution helper. The adapter targets the **pinned package's actual capabilities**,
not unshipped changes in other BuildX branches. Arguments are passed individually,
including values with spaces. Known native option spellings are preserved;
explicit MSBuild property overrides remain on the original SDK path.

| `dotnet build` input | Pinned-package mapping or fallback |
| --- | --- |
| `-c` / `--configuration`, `-f` / `--framework` | Forward original separated, colon, or equals spelling/value tokens to the package's native parser. |
| `-v` / `--verbosity` / MSBuild verbosity aliases | Forward unchanged, including `-v:minimal`. |
| `/p:Name=Value`, `-property:...`, other property-prefix aliases | Stock SDK for **all** explicit properties, including `Configuration` or `TargetFramework` expressed this way; emit a property-override explanation. Accepting a property syntactically does not establish cache correctness. |
| `--nologo`, `--no-logo`, `-nologo`, `/nologo` | Forward unchanged for native suppression. The Agent Mode activation notice remains. |
| `--no-restore` | Forward unchanged. |
| `--no-incremental` | Forward the package's existing rebuild alias unchanged; never rewrite it as `--force`. The package may perform one stock Rebuild internally rather than use its resident engine. |
| `--output` / `-o`, `--artifacts-path`, `--version-suffix` | Stock SDK until their cache identity/invalidation semantics are established; do not translate these into generic properties. |
| `--force` | Stock SDK: this means forced **restore**, not Rebuild; BuildX rejects it rather than misinterpreting it. |
| `--no-dependencies`, explicit `BuildProjectReferences` property | Stock SDK. The package now supports exact no-dependencies via one ordinary build, but adding a client hop would not accelerate it. |
| Explicit targets such as `/t:test`, binary-log/logger switches | Stock SDK; do not silently drop targets, requested log paths, or logging behavior. |

Help, directives, queries, multiple/missing/ambiguous targets,
file-based apps, other verbs, and other switches stay with the SDK **before** any
activation message or tool launch. This includes runtime/architecture/self-contained
switches, restore-specific options, and disabling build servers. Nonempty ambient
`Configuration` or `Platform` also remains stock because the pinned package does not
reconcile that environment with resident-server identity. Broader environment parity
is still upstream work; passing all arguments is not a substitute for that work.
This is a bounded prototype, not a claim of universal build-system compatibility.
Configuration and target framework are dedicated request/cache dimensions in the
pinned package and are forwarded as typed native options. This does not enable
user-supplied generic properties.
Typed values containing semicolons, commas, or quotes remain stock because the native
client still represents them as MSBuild assignments internally. Uppercase MSBuild
verbosity spellings also remain stock rather than reaching its case-sensitive parser.
Duplicate configuration/framework options retain the SDK's own parse errors instead
of being reinterpreted using the package's last-value-wins behavior.
Leading root options and response files use the SDK's already-parsed tokens; expanding
a response file does not bypass argument eligibility or change the original stock
fallback invocation.

On activation the CLI emits a short localized runtime message. It pins the package's
`BUILDX_SDK_PATH` to the already selected SDK, supplies the selected host/root to the
child, explicitly selects the packaged server mode (`--server`) for BuildX, and prevents recursive dispatch.
Standard SDK process/reaper infrastructure preserves streams, working directory,
interruption handling, and the child exit code. A failed accelerator build is **not**
retried through another engine. Resident-server correctness and broader project/custom
target compatibility remain properties of the experimental package.

### TestX routing

Eligible ordinary `dotnet test` invocations use TestX with the same Agent Mode policy,
installed-tool/acquisition path, selected SDK/host context, recursion bypass, and
acquisition-only stock fallback as builds. The original VSTest runner selection is
retained; the SDK does not switch a Microsoft.Testing.Platform invocation to VSTest.
MTP remains stock with `unsupported-test-runner` until separately qualified.

The guarded TestX path supports unambiguous project/solution discovery, the qualified
configuration/framework/verbosity/no-restore/logo options, and VSTest filters,
loggers, settings, result paths, collectors, blame options, and runner arguments after
`--`. Built assemblies, file-based apps, unknown options, environment overrides,
runtime/device selection, custom build properties/targets/loggers, output/artifacts
overrides, and disabling build servers remain stock before tool acquisition or launch.
Explicit `dotnet testx` still exposes the tool's complete interface.

### Evaluation setup and routing diagnostics

On XiaoYun's Windows machine, use a checkout containing these SDK changes and run the
same `Setup` and `Verify` steps above. No globally installed SDK or persistent PATH
changes are needed. Then open a configured shell in the evaluation repository:

```powershell
pwsh -NoProfile -File .agents\skills\agent-mode-buildx\scripts\Prototype.ps1 Shell `
  -WorkingDirectory C:\path\to\evaluation-repository
# In that shell, check the selected SDK before starting the agent/evaluation harness:
dotnet --version
```

Start the agent from that shell so it inherits the custom SDK/tool environment. Keep
its normal `dotnet build` and `dotnet test` commands. Preserve the repository's `global.json`: if it
selects an older SDK, routing will not be added by changing PATH alone. Confirm that
the reported version is the custom SDK, and keep the actual agent detection markers;
use `DOTNET_AGENT_MODE=on` only for an explicitly forced control.

Routing is reported on the console, where the agent can see it in the command result.
An accelerated invocation prints `Agent mode: using experimental buildx.` (or `testx`
for qualified VSTest runs) at normal
verbosity. When Agent Mode is enabled but declines an incompatible request, stderr
prints `Agent mode: using the stock SDK (<reason>).` before the original SDK handler
runs. Stable reason codes such as `unsupported-option:no-dependencies` explain why
acceleration was not used. Nested bypass invocations do not repeat these notices;
ordinary no-agent/disabled calls stay quiet unless verbosity is raised.
Query stdout stays machine-readable.
Explicit property overrides instead produce the clearer
`Agent mode: <tool> skipped due to MSBuild property override; using the stock SDK (msbuild-property-override).`
(where `<tool>` is `buildx` or `testx`) without printing the property name/value.

For post-benchmark analysis, attach the console notice and harness-reported exit code
to the originating tool call, then group stock fallbacks by their parenthesized reason
code. The codes are not localized; the prototype shell also selects English UI output
for consistent notice text. Keep routing and success/failure as separate fields:
BuildX/TestX can fail, and a stock fallback can succeed. No coverage threshold or
representative-command survey is required before handing off the prototype; examine
fallback frequency after the benchmark. A missing notice is not evidence that BuildX
or TestX ran: disabled/no-agent and non-execution paths may be silent.

At detailed/diagnostic verbosity (for example `-v:diag` or `--diagnostics`), stderr also includes
the exact translated `buildx` or `testx` command (`Agent mode <tool> command: ...`)
**only when it is launched**. There is deliberately
no fictional `buildx`/`testx` command for an incompatible request. High-verbosity output can
contain property values/secrets; do not enable/share it indiscriminately.

The SDK writes no separate Agent Mode routing files. For later evaluation, use the
agent/harness's captured stdout, stderr, and exit code. The prototype's own `Verify`
script still retains its test logs/results; those are not SDK runtime logging.
A BuildX/TestX notice means the real client was selected, not proof of resident engine use
or a performance gain: the package's own output may show an internal stock build,
a no-op, or resident execution.

### GitHub Copilot CLI

The same scoped environment works with the standalone GitHub Copilot CLI. Verify that
`copilot --version` resolves to an installed CLI, not an unprovisioned editor launcher.
Open the configured `Shell -WorkingDirectory C:\path\to\consumer` described above,
then start `copilot` there. Leave `DOTNET_AGENT_MODE` unset or `auto`; do not manufacture
an agent marker or force mode `on` for this check.

The earlier BuildX-only profile was exercised with Copilot CLI 1.0.105. Its shell tool set
`COPILOT_CLI=1`, which the [shared detector](../../src/Cli/dotnet/Telemetry/LLMEnvironmentDetectorForTelemetry.cs)
already recognizes. With inherited agent markers cleared, the non-agent control stayed
stock, while the actual CLI agent's ordinary `dotnet build` calls used BuildX.
For a smoke test, ask the agent to build and execute a small application, repeat without
edits, change a printed literal, and rebuild and execute it again. Require actual output
changes and unchanged assembly hash/timestamp for the no-op case, not just a successful
agent summary. An explicit property such as `-p:AgentModeCliProbe=stock-control` should
still produce the stock fallback notice and preserve the property. Capture the CLI's
local transcript for evidence; this exercise is not a performance benchmark.

## Follow-up work

This checklist tracks prototype integration work, not the full Agent Mode roadmap
or a committed delivery schedule.

### Per-repository configuration (`.config/agent-mode.json`)

**Status:** proposed design; not yet implemented.

`.config/dotnet-tools.json` is intentionally scoped to pinning .NET tool package
versions. As Agent Mode grows beyond BuildX/TestX (for example, Roslyn compiler
caching, terminal-logger adjustments, or future accelerators), repositories need a
checked-in way to opt out of Agent Mode entirely or disable specific optimizations
without requiring every contributor or agent harness to set environment variables.

Proposed separation and contract:

- **File location and discovery:** `.config/agent-mode.json` (next to
  `.config/dotnet-tools.json`), discovered by walking up from the working directory
  with `isRoot` termination, or potentially a section in `global.json`. Keeping it in
  `.config/agent-mode.json` avoids coupling Agent Mode policy to the native muxer's
  `global.json` SDK-selection parser.
- **Schema scope:** Top-level repo policy (e.g., `"mode": "auto" | "off"`, or
  `"enabled": true | false`) plus per-optimization switches (e.g., `buildx`, `testx`,
  `roslynCompilerCache`, `terminalLogger`) so a repo can keep Agent Mode on while
  disabling one incompatible optimization. Keep tool-package version pinning in
  `.config/dotnet-tools.json` rather than duplicating NuGet version logic.
- **Precedence:** The internal `__DOTNET_AGENT_DISPATCH_BYPASS=1` recursion guard and explicit environment overrides
  (`DOTNET_AGENT_MODE=off` / `on`) take precedence over repo configuration; repo
  configuration overrides SDK defaults (`auto`). A repo file should be able to narrow
  or disable optimizations, not force-enable Agent Mode when `DOTNET_AGENT_MODE=off`
  is set or outside a detected agent session unless explicitly desired.
- **NativeAOT readiness:** Use a small, flat schema with source-generated
  `System.Text.Json` serialization so both managed and future NativeAOT dispatch can
  read it cheaply without reflection.
- **Diagnostics:** Emit a distinct stock-fallback reason code (such as `repo-disabled`
  or `repo-optimization-disabled`) when repo configuration declines an optimization,
  and validate unknown/malformed JSON clearly rather than failing silently.

### Roslyn compiler-cache opt-in

**Status:** strategy only; not enabled by this prototype yet.
[dotnet/roslyn#86078](https://github.com/dotnet/roslyn/pull/86078) merged on
27 October 2026 and adds the `UseRoslynCompilerCache` MSBuild opt-in.
The [Roslyn contract at that revision][roslyn-cache] supports C# and VB on the
.NET compiler-server path. It enables deterministic compilation/source-root mapping,
disables Source Link, and stops automatically appending the source revision to
informational version. These are observable build/debugging metadata changes,
not merely an alternative location for cached outputs.

The rebased SDK's [`Microsoft.Net.Compilers.Toolset` pin](../../eng/Version.Details.props)
is `5.14.0-1.26564.101`,
and its assembled Roslyn targets contain the `UseRoslynCompilerCache` property group.
The earlier missing-targets dependency gate is therefore resolved by upstream flow.
This integration still does not enable the property. Neither its presence nor a
successful build proves compiler-cache use or diagnostic parity.

Recommended implementation sequence:

1. **Qualify the containing compiler payload.** This baseline already supplies the
   targets; verify the matched compiler/task/targets payload before enabling caching.
   Keep consuming it through the SDK's normal dependency/layout owners. Do not
   hand-edit generated dependency props, update unrelated dependencies, or reproduce
   Roslyn's feature/path/metadata recipe in the CLI. Keep the existing BuildX package
   pin unchanged.
2. **Make caching a separate Agent Mode capability.** Reuse the telemetry detector and
   explicit Agent Mode enable/disable policy, but do not require BuildX provisioning,
   argument eligibility, or a successful redirection. The default should reach both
   ordinary MSBuild compilation (including build preparation in `run`/`test`) and the
   BuildX path. This does not require redirecting `dotnet test` itself. Dispatch
   recursion bypass must suppress re-dispatch, not clear inherited compiler-cache
   settings.
3. **Use Roslyn's umbrella property, not raw user-property rewriting.** Apply a scoped
   `UseRoslynCompilerCache=true` default before MSBuild evaluation/client/server startup,
   without overwriting an explicit environment/project/CLI opt-out. An environment
   default is one supported transport and allows normal project/MSBuild precedence;
   verify that every in-process and resident evaluation sees the intended value.
   Do not route a caller's arbitrary `-p:` overrides to BuildX. Reuse/audit the existing
   [LLM build-adjustment hook](../../src/Cli/dotnet/Commands/Run/CommonRunHelpers.cs)
   for stock paths, while accounting for BuildX bypassing that hook.
4. **Separate cache/server identities.** Start with a trusted, per-user cache outside
   worktrees so equivalent compilations in fresh worktrees can reuse it. Respect
   explicit Roslyn cache-location features and `ROSLYN_CACHE_PATH`. Set no low-level
   path variable while caching is off: Roslyn can use that variable to enable caching
   independently of the umbrella property. Stop/restart the owned BuildX/compiler
   processes when switching profiles, and isolate BuildX cache/provenance state across
   cache-on/off or toolchain changes; the pinned BuildX package's environment-identity
   limitations make late ambient mutation unsafe.
5. **Prove use and correctness, then expose the profile.** Test C# and VB cache stores
   and actual hits across two real source-controlled worktrees, including after a
   compiler-server restart. Verify DLL/PDB/reference/XML outputs, source/define/
   reference/analyzer/generator edits, failures, explicit opt-outs, no-agent controls,
   and stock fallback plus resident BuildX execution. Respect
   `UseSharedCompilation=false`; unavailable compiler-server caching is not a cache hit.
   A same-worktree BuildX/MSBuild no-op is also not a Roslyn cache hit.

**Upstream correctness qualification:** the linked Roslyn revision documented that
cached successful compilations did not replay warnings/other diagnostics. Re-run the
earlier `CS1030` warning-replay negative control with this payload and pursue any
reproduced defect in Roslyn; SDK logging cannot reconstruct lost diagnostics. Until
diagnostic parity is established, enabling this would be an explicitly experimental
benchmark profile with that limitation disclosed, not a claim of diagnostic parity.
The opt-in's Source Link/versioning changes also need to be accepted and documented;
custom repository versioning may still prevent cross-worktree hits.

For measurement, compare stock/BuildX with Roslyn caching off/on as separate axes.
Keep metadata normalization constant when attributing cache speedups. Prove hit/miss
with compiler-server evidence (documented cache statistics/events), and summarize
requested versus effective caching on the console rather than adding an SDK disk
logger. Retain per-user access controls: cache contents are trusted compilation inputs.

### Cross-platform demo setup (macOS first)

**Status:** not started; setup and verification currently support Windows only.
The goal is the same ordinary `dotnet build` demo on macOS, starting with Apple Silicon.
Intel macOS and Linux need separate execution evidence before claiming support.

- [ ] Make [Prototype.ps1](../../.agents/skills/agent-mode-buildx/scripts/Prototype.ps1)
  select platform-appropriate executable names, paths, SDK bootstrap/build entry points,
  and NativeAOT library names rather than assuming `.exe`, `build.cmd`, and
  `dotnet-aot.dll`.
- [ ] Replace `Get-CimInstance Win32_Process` with portable server identity/reuse checks,
  retaining workspace-scoped shutdown and confirmation that the owned server exits.
- [ ] Keep the [generated apphost and Win32 manifest workaround](../../.agents/skills/agent-mode-buildx/scripts/CreatePackagedServerHost.cs)
  Windows-only. On Unix, qualify the package's managed-server launch path; verify
  captured output reaches EOF promptly, the resident server is reused, and cancellation
  and shutdown work. Do not substitute `--no-server` and call it equivalent evidence.
- [ ] On an actual Mac with PowerShell 7, SDK build prerequisites, and authorized internal
  feed access, acquire the real pinned package and verify initial/repeated/edited builds,
  executed outputs, selected SDK, argument forwarding, telemetry opt-out, stock controls,
  and failure propagation in managed and NativeAOT-enabled entry modes.
- [ ] Update this guide and the [agent skill](../../.agents/skills/agent-mode-buildx/SKILL.md)
  with executable Mac setup/run/cleanup instructions and retain exact versions,
  architecture, resident-server identity, and validation results. Keep untested platforms
  explicitly marked as unvalidated.

**Planning estimate:** roughly half a day for the script port and an Apple Silicon
validation pass, assuming Mac access, prerequisites, and feed authentication are ready.
This is not a deadline; an upstream package/daemon issue or additional platform
qualification can extend the work.

### NativeAOT SDK-side Agent Mode dispatch

**Status:** not started; feasibility and performance investigation, not an implemented
native fast path.

The SDK already has a [NativeAOT CLI library](../../src/Cli/dotnet-aot/DESIGN.md)
loaded by the `dotnet` host. The proposal is to compile the shared Agent Mode
detection/eligibility/dispatch logic into that existing native CLI and invoke the
external tool from there. This could avoid initializing CoreCLR and the managed
`dotnet.dll` merely to dispatch an eligible build.

Agent Mode must work when an installed SDK selects the native CLI entry point.
That does not mean the build handler itself already runs natively:
[the AOT command configuration](../../src/Cli/dotnet/Parser.cs) currently leaves
`build` on managed fallback, and
[NativeEntryPoint](../../src/Cli/dotnet-aot/NativeEntryPoint.cs) hosts `dotnet.dll`
through hostfxr. This prototype therefore works from either entry mode, but its
Agent Mode hook executes only after that managed initialization. Native entry is
the default when the native CLI is available and enabled; this is not a claim that
every installed SDK version/platform ships it.

The target final state is native SDK-side dispatch for eligible agent builds,
with managed fallback retained for unsupported shapes, cold package acquisition,
and first-run work that needs it. No intrinsic AOT incompatibility in agent
detection or process launching has been established. The known gaps are the
unlinked dispatcher, the MSBuild-dependent discovery utility, missing
original-argument/host-context plumbing, and managed-only `ToolExecuteCommand`
(`dnx`) acquisition when no installed or `PATH` tool resolves; a clean
native publish and execution proof are still required. This does not require
compiling the MSBuild engine with AOT.

This SDK-only option is distinct from loading the BuildX engine into the SDK or
the generated native apphost used by this demo. It would leave the external
BuildX client/server unchanged and may still incur their managed-runtime startup.
A complementary [native Agent Mode tool option](#nativeaot-agent-mode-tool-with-an-integrated-build-client)
could address client startup as well; the two optimizations can be investigated
independently or together.

- [ ] Measure the current managed handoff and external-client startup separately to
  establish whether SDK-side native dispatch removes a meaningful cost.
- [ ] Assess the shared [dispatcher](../../src/Cli/dotnet/AgentModeBuildxDispatcher.cs)
  and [invocation boundary](../../src/Cli/dotnet/CommandInvocation.cs) for AOT
  compatibility. Reuse the existing telemetry detector and localized resources;
  do not create a second parser, detector, or policy implementation.
- [ ] Audit the native source/dependency closure. Directory discovery currently calls
  [SolutionAndProjectUtility](../../src/Cli/dotnet/Commands/Test/MTP/SolutionAndProjectUtility.cs),
  whose source file also contains MSBuild-dependent test logic and is excluded from
  [AotSourceFiles.props](../../src/Cli/dotnet-aot/AotSourceFiles.props). Extract/reuse
  the pure discovery helper if needed rather than importing that whole utility.
- [ ] Stage tool resolution and launch in AOT:
  1. Share an AOT-safe context configurator (using `SdkPaths.SdkDirectory` and the host
     path) and `GetSubArgumentsWithResponseFiles` in `TryInvokeExternalCommand` so
     already-resolved/installed `dotnet-buildx`/`dotnet-testx` aliases launch directly
     from AOT, deferring to managed only when resolution misses.
  2. For one-shot `dnx` tools, either add a narrow read-only AOT cache lookup for
     already-downloaded packages (falling back to managed for cold installs and feed
     probes) or AOT-qualify `ToolExecuteCommand`/`ToolPackageDownloader` (migrating
     `PortableRuntimeIdentifierGraph.json` lookup from `AppContext.BaseDirectory` to
     `SdkPaths.SdkDirectory` and auditing `NuGet.ProjectModel`/trim safety and size
     impact).
- [ ] Wire original arguments and authoritative host/selected-SDK context through the
  native entry point. Preserve eligibility, opt-out, recursion bypass, working
  directory, streams, errors, exit codes, and cancellation. Unsupported or
  first-run-dependent cases must retain managed fallback before any tool launch or
  activation message; never retry a tool failure through another engine.
- [ ] Follow the [NativeAOT integration workflow](../../.agents/skills/add-dotnet-aot-command/SKILL.md):
  validate a clean native publish, actual redist/native execution, separated SDK
  layout, managed/native contract parity, and native binary-size impact. Prove that
  the eligible request bypassed managed CLI fallback; the existing
  `DOTNET_CLI_ENABLEAOT=true` demo checks alone do not prove native dispatch.
- [ ] Compare whole-command cold, warm/no-op, and edited-build timings with the
  current path, using the same pinned package and observing the actual dispatch
  route and resident-server reuse. Record remaining managed startup costs and any
  size/correctness trade-offs. Treat a speedup as a hypothesis until measured.

### NativeAOT Agent Mode tool with an integrated build client

**Status:** proposed design option; no new tool or command is implemented, and the
example name is not a settled public contract.

Consider a separately serviced tool such as `dotnet-agent-mode build`, invoked by the
SDK rather than learned or explicitly selected by the agent. The user's entry point
would remain ordinary `dotnet build`. The tool could provide a home for BuildX and
future toolchain integrations without moving those implementations into the SDK.

For the build integration, assess compiling the BuildX **client** into this tool
with NativeAOT, as build-time library/source composition. That could avoid launching
the existing managed BuildX client as another process. The resident MSBuild server
could remain managed and separate, communicating with the native client through its
existing IPC protocol; this does not assume MSBuild itself can be compiled with AOT.
This is not dynamically loading an arbitrary managed client DLL into a native binary.

- [ ] Define the SDK-to-tool command/context contract and retain normal SDK selection,
  argument semantics, eligibility, opt-out, recursion protection, cancellation, and
  exit-code handling. Keep `dotnet-agent-mode build` an internal delegation path,
  not a requirement for models or users to issue a new verb.
- [ ] Compare delegation to an existing `buildx` executable with build-time composition
  of its client into the native Agent Mode tool. Identify the client API/refactoring,
  trim/AOT compatibility, dependency, and binary-size work required. A wrapper that
  merely starts the managed client still pays its startup cost.
- [ ] Provision the appropriate native tool per OS/architecture and explicitly pin
  compatible tool/client/server versions. Preserve independent servicing from the
  SDK and rollback; do not assume the current managed NuGet package already contains
  the proposed native payload.
- [ ] Prove real initial/repeated/edited builds, server reuse, diagnostics,
  failures/cancellation, unsupported-request behavior, and cleanup without replaying
  failed work. Record which tool actually executed and which SDK/server it used.
- [ ] Measure managed versus native SDK dispatch and managed versus integrated native
  client as separate axes, including their combined path. Compare whole-command
  cold and warm timings, process/runtime startup, and size. A tool-only change still
  pays the SDK's managed fallback until SDK-side native dispatch is implemented.

[fastbuild-client]: https://devdiv.visualstudio.com/DevDiv/_git/vs-green?path=%2Fbuildx%2FBuildX%2FServer%2FServerClient.cs&version=GC9f741fb41067df8677ef4ab2856558ba057f2e0b
[fastbuild-server]: https://devdiv.visualstudio.com/DevDiv/_git/vs-green?path=%2Fbuildx%2FBuildX.Server%2FServerHost.cs&version=GC9f741fb41067df8677ef4ab2856558ba057f2e0b
[fastbuild-loop]: https://devdiv.visualstudio.com/DevDiv/_git/vs-green?path=%2Fbuildx%2FBuildX.Server%2FBuildLoop.cs&version=GC9f741fb41067df8677ef4ab2856558ba057f2e0b
[roslyn-cache]: https://github.com/dotnet/roslyn/blob/a30cbe10aca4e742ef6dcea4fdb0069c4b3bd736/docs/compilers/Design/compiler-output-cache-experiment.md
