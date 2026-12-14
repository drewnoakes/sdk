---
name: agent-mode-buildx
description: >-
  Provision, run, and verify the local .NET Agent Mode BuildX/TestX profile. Use when an
  agent needs ordinary dotnet build or qualified dotnet test to use the pinned internal
  tools through a custom SDK, or needs to reproduce or clean up that environment.
license: MIT
---

# Local Agent Mode with BuildX and TestX

This is a Windows/PowerShell 7 pinned qualification profile. The SDK also supports
normal in-process `dnx` acquisition; this profile deliberately selects explicit
internal-package versions instead. Read the
[Agent Mode overview and BuildX integration guide](../../../documentation/project-docs/agent-mode.md#buildx-integration).
Mac demo enablement is tracked in the guide's
[cross-platform follow-up checklist](../../../documentation/project-docs/agent-mode.md#cross-platform-demo-setup-macos-first);
do not remove the platform guard without completing the port and real-platform checks.
Roslyn compiler caching is not enabled by this setup yet; its
[integration strategy and qualification gates](../../../documentation/project-docs/agent-mode.md#roslyn-compiler-cache-opt-in)
are tracked separately from BuildX routing.

1. From the root of your `dotnet/sdk` checkout on Windows (a regular clone or Git worktree), run
   `pwsh -NoProfile -File .agents\skills\agent-mode-buildx\scripts\Prototype.ps1 Setup`.
   It bootstraps the SDK pinned by `global.json`, installs exactly
   **Microsoft.DotNet.BuildX and Microsoft.DotNet.TestX 11.13.95-preview** into that checkout, builds a Release redist,
   and creates the native apphost and unchanged packaged server bundle under
   `artifacts\agent-mode\build-server\<version>`. Keep the scoped `BUILDX_SERVER_EXE`
   mitigation from the earlier Windows capture-EOF issue until the unmodified
   managed-sidecar launch is separately qualified. Add `-Interactive` only when the
   existing Azure Artifacts credential provider needs sign-in. Do not copy tokens or
   add credentials to the repository.
   There is no automatic update: the checked-in script pins the version and package
   SHA-256 hashes, and setup/run reject a mismatched installation or server payload pair. Change the pins only as an
   explicit upgrade using the guide's
   [qualification and rollback procedure](../../../documentation/project-docs/agent-mode.md#updating-the-pinned-buildx-package).
   Keep this published pin rather than packaging/substituting a local tool. Follow the
   [native-CLI qualification checklist](../../../documentation/project-docs/agent-mode.md#native-cli-package-migration)
   for subsequent package upgrades; the current pin already supports native typed options.
2. Run the same script with `Verify`. Require its real-package build/no-op/edit checks
   and VSTest execution, failure/recovery, alias, and output checks
   to pass; the activation banner or a fake provider alone is not end-to-end evidence.
   Inspect `artifacts\agent-mode\verification.json` and the adjacent per-command logs.
3. Keep the model's entry points as `dotnet build` and `dotnet test`. For an interactive environment, use
   `Shell -WorkingDirectory C:\path\to\consumer` after verification; agents should instead use an explicitly scoped process
   environment as documented. Preserve the consumer's SDK selection, and confirm that
   the selected SDK is this custom redist before expecting routing.
   The [compatibility matrix and evaluation guide](../../../documentation/project-docs/agent-mode.md#evaluation-setup-and-routing-diagnostics)
   explain supported argument translations and console routing notices. Retain the
   agent's captured console output for evaluation; stock fallbacks are not accelerator wins.
   MTP and unqualified test shapes remain stock. Explicit aliases also work without
   Agent Mode; otherwise eligible agent commands may acquire missing tools through the
   shared in-process `dnx` handler using the consumer's NuGet configuration.
   Only use detailed/diagnostic command-line output when property values are safe to log.
4. Use the repository [run-tests](../run-tests/SKILL.md) workflow with the
   `AgentModeBuildxTests`, `AgentModeTestxTests`, and `ToolCommandAliasesTests` filters for SDK regression tests. The real-package verification
   is additional evidence, not a replacement for those tests.
5. Run `Stop` to stop both sample workspaces' resident servers and the private SDK's
   MSBuild/compiler servers. Do not terminate other dotnet processes or remove shared
   installations/caches.

The [dispatcher](../../../src/Cli/dotnet/AgentModeBuildxDispatcher.cs) owns eligibility,
argument translation, and child context. It calls the
[telemetry LLM detector](../../../src/Cli/dotnet/Telemetry/LLMEnvironmentDetectorForTelemetry.cs)
directly, independently of telemetry upload. Do not introduce another detection list
or broaden the supported argument set without parity coverage.
