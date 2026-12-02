# Azure Pipelines build and release

This migration removes GitHub federation to the Corp tenant and moves CI and
release to Azure Pipelines. The federated credentials have already been removed.
**Do not recreate the GitHub federated credentials**,
restore `AZURE_CREDENTIALS`, or add a client secret as a workaround.

This repository supplies YAML and scripts. PR validation is hosted in
**`avs-oss/Public`**; the official build, signing, integration and release
pipeline is a **OneBranch** pipeline in **`msazure/One`**. The
**OSS-FSharp-Consumption** dependency feed lives in `avs-oss/Public`.
Administrators must complete the setup below before enabling trusted runs.

## Two definitions, not two release paths

| Definition | Host | YAML path | Governed template | Authorization |
|---|---|---|---|---|
| PR validation | `avs-oss/Public`, `DatatypeChannels.ASB-PR` (ID 10) | `/.pipelines/azure-pipelines-pr.yml` (stage in PR-only `/.pipelines/build.yml`) | `v1/1ES.Unofficial.PipelineTemplate.yml@1esPipelines` | Untrusted, isolated pools; no Azure, signing or publishing resources |
| Official | `msazure/One`, created through Start Right | `/.pipelines/OneBranch.Official.yml` | `v2/OneBranch.Official.CrossPlat.yml@templates` | Protected master, restricted queues and approved resources |

The PR entrypoint uses the repository alias `1esPipelines`
(`1ESPipelineTemplates/1ESPipelineTemplates`, `refs/tags/release`). The official
entrypoint uses the alias `templates` (`OneBranch.Pipelines/GovernedTemplates`,
`refs/heads/main`) with `release.category: NonAzure`. The two entrypoints share
no stage template: `build.yml` is used only by PR validation.
The PR definition never supplies an artifact to the official one, and there is
no pipeline-completion release trigger. Do not authorize the PR definition for
the integration connection, the NuGet connection or any official resource.

The earlier official definition in `avs-oss/Public` (ID 11) no longer exists and
must not be recreated; the earlier 1ES official entrypoint was deleted. An earlier
disabled PR definition in `msazure/One` (487767) should be deleted at cutover,
together with its leftover GitHub webhook.

## Behavior (after administrator prerequisites)

| Invocation | Build/package | Service Bus tests | NuGet publication |
|---|---|---|---|
| PR targeting master (PR definition) | Yes, unsigned, no credentials | No | Never |
| Draft PR | Not automatically | No | Never |
| Master push (official) | Yes, signed | Yes | Never |
| Tag push | Not triggered | No | Never |
| Manual master run, default parameters | Yes, signed | Yes | Never |
| Manual master run, `publishPackage: true` | Yes, signed | Required | Only after release approval |
| Manual tag or feature-branch run (official) | Stages skipped | No | Never |
| Manual PR-definition run | Yes, unsigned candidate | No | Never |

`build.fsx` is the single entrypoint for local and pipeline orchestration.
It uses the existing FAKE target engine, not a wrapper or a separate dispatcher.
The two YAML entrypoints remain separate trust boundaries. PR packages are
**untested, unsigned candidates**, not releasable outputs.

## PR validation (`avs-oss/Public`)

The single Build job checks out the repository, runs `UseDotNet@2` with
`useGlobalJson: true`, then `script: dotnet fsi build.fsx -t ci`. There are no
PowerShell steps, credentials, signing, `NuGetAuthenticate` or Azure login.
The job declares `templateContext.outputs` with `output: pipelineArtifact`
(artifact `drop`), so 1ES controls output scanning. Restore is anonymous from
`OSS-FSharp-Consumption`.

Pools are nonsecret definition variables, with queue-time overrides disabled:

| Purpose | Variables | Current value | `os` |
|---|---|---|---|
| Build job | `PR_POOL_NAME`, `PR_POOL_IMAGE` | `avs-management-1es-arm64-pool-westus2`, `avs-management-azure-linux-3-arm64-1es-image-westus2` | `linux` |
| Source analysis | `PR_SOURCE_ANALYSIS_POOL_NAME`, `PR_SOURCE_ANALYSIS_POOL_IMAGE` | `avs-management-1es-hosted-pool`, `avs-management-windows-2025-1es-image` | `windows` |

The build runs on **Azure Linux 3 ARM64** because the shared Ubuntu build compute
is being retired and open-source builds must use the Azure Linux pool. Source
analysis stays on Windows. The definition uses the `Public` GitHub App connection.
ADO pools are organization-scoped, so these `avs-oss` pools cannot serve a
definition in `msazure/One`. These pools are shared with other AVS projects and
rely on 1ES ephemeral agents for isolation; confirm that with the pool owners and
authorize them for the PR definition only. An image is an identifier available
**in that pool**, not an arbitrary `vmImage` label.

PR run 1422 passed on the earlier Windows build image. **The Linux ARM64
configuration has not run yet.**

## Official pipeline (`msazure/One`, OneBranch)

The official YAML triggers on master pushes and has `pr: none`. Every custom
stage also requires repository `Azure/DatatypeChannels.ASB` and
`refs/heads/master`. All jobs use OneBranch Windows containers.

1. **build** (job `build`): `UseDotNet@2` → `build.fsx -t official-compile` →
   `onebranch.pipeline.signing@1` with `signing_profile: external_distribution`
   on `out\drop.signing\*.dll` → `build.fsx -t official-pack` →
   `onebranch.pipeline.signing@1` with `cp_code: CP-401405` on
   `out\drop\nuget\*.nupkg` → `build.fsx -t official-stage`.
   `ob_outputDirectory` is `out\drop`, published by OneBranch as artifact
   `drop_build_build`. Signing inputs stay in the sibling `out\drop.signing`,
   outside the uploaded artifact.
2. **integration** (job `integration`, `lockBehavior: sequential`): checkout with
   `fetchDepth: 0` → `UseDotNet@2` → `build.fsx -t check-trust` (master ancestry,
   before Azure login) → download `drop_build_build` from the current run to
   `$(Pipeline.Workspace)\drop` → `AzureCLI@2` with the shared connection
   `ADO-AVS-OSS-Access` running `build.fsx -t integration` against
   `datatype-channels-ci.servicebus.windows.net` → `PublishTestResults@2`.
   Missing results, zero tests, failed tests or skipped tests fail integration.
3. **release** (only when the queue-time parameter `publishPackage` is `true`):
   requires a manual run of `refs/heads/master` and
   `dependencies.integration.result == 'Succeeded'`. It sets
   `ob_release_environment: Production` and runs as a deployment job
   (`ob_release_usedeploymentjob: true`) against the ADO environment
   `DatatypeChannels-ASB-Release`, whose approvals gate the push. It uses a
   `type: release`, `os: windows`
   pool and receives the drop through a governed `templateContext.inputs`
   `pipelineArtifact`. It runs `UseDotNet@2` from the drop's `global.json`,
   then `build.fsx -t publish`, then `DotNetCoreCLI@2` `push` with
   `nuGetFeedType: external` and `publishFeedCredentials:
   DatatypeChannels-ASB-NuGetOrg`.

Signature checks are real, not markers. `official-pack`, `official-stage`,
`integration` and `publish` verify the first-party DLLs with Windows PowerShell's
`Get-AuthenticodeSignature`: the signature must be valid, embedded, timestamped
and issued to a subject starting with `CN=Microsoft Corporation,`. This catches a
mistyped OneBranch profile, which would otherwise silently fall back to a
different signer. Packages are checked with `dotnet nuget verify --all`.
Only the two first-party DLLs are signed; third-party dependencies are never
re-signed. Packing uses the signed bytes with `--no-build --no-restore`.

`build.fsx -t publish` validates the package filename and nuspec ID/version, the
SHA256 recorded at build time, equality of the packaged and tested library, and
both signatures. It does not push: the native `DotNetCoreCLI@2` task owns the
NuGet credential. No duplicate-skip option hides publication errors; repeating a
successful publish fails on nuget.org, so inspect the existing package before
retrying. OneBranch release jobs have no checkout, so the drop carries
`build.fsx`, `global.json`, `NuGet.config`, `RELEASE_NOTES.md` and
`package.sha256` alongside `nuget/` and `tests/`. The hash file is a consistency
check, not a signature or a substitute for governed provenance.
`publish-check` also requires `INTEGRATION_SUCCEEDED=true`, mapped only by the
gated release job; it is not an approval mechanism.

There is no ESRP registration, ESRP connection or ESRP variable, no
`NuGetAuthenticate`, no restore service connection and no release variable group.
OneBranch signing and the external NuGet connection replace them.

The YAML includes owner-approved runtime SDK downloads: `UseDotNet@2` fetches the
`global.json`-pinned SDK (**10.0.403/latestPatch**) from
`builds.dotnet.microsoft.com` because the images have no .NET.

### One target surface, separate dependency graphs

All targets have descriptions in FAKE's listing. Introspection target bodies do
not load release notes or settings, look up secrets, authenticate, provision,
publish, or execute any inspected target bodies.

```powershell
dotnet fsi build.fsx -- --help
dotnet fsi build.fsx --list
dotnet fsi build.fsx -t graph ci official-compile official-pack official-stage integration publish test
dotnet fsi build.fsx --write-info "$env:TEMP/asb-targets.json"
```

| Target | Hard dependency graph / behavior |
|---|---|
| `check` | Offline contract checks only; requires external scratch `CHECK_DIRECTORY` |
| `ci` | `ci-preflight` and `check` → `ci-meta` → `ci-restore` → `ci-build` → `ci-package` → `ci-stage` → `ci` |
| `signing-preflight` | Trusted repository/master/reason on Windows; no signing configuration or resource lookup |
| `official-compile` | `signing-preflight`, then the `ci-build` closure (including checks); isolate only the two first-party DLLs in `drop.signing/`; **no pack/stage** |
| `official-pack` | Standalone resume after DLL signing: verify signatures/run versions, copy exact bytes into build/test outputs, pack with `--no-build --no-restore` |
| `official-stage` | Standalone resume after NuGet signing: verify actual signatures and byte equality, stage the test runtime closure and write the final hash |
| `check-trust` | Trusted repository/master/reason and Git ancestry; executed before Azure login |
| `integration` | `check-trust` → `integration-artifact` → `integration`; no build/pack |
| `publish` | `publish-check` → `publish-artifact` → `publish`; **no checkout, Git, clean, restore, build, pack, live tests or push** |
| `release` | Alias depending only on `publish` |
| Local `test` (default) | Existing `clean` → `restore` → `meta` → `build` → `test`; **contacts Azure** |
| Local `package` | Existing local build graph → `package`; development output, not release input |
| Local `init` | Explicit developer provisioning only; never a dependency of CI or introspection |

For `ci`, set `ARTIFACT_DIRECTORY`, `CHECK_DIRECTORY`, `BUILD_BUILDID` and
`PACKAGE_PATCH_OFFSET`; YAML provides these through variables and step
environment mappings. Privileged target bodies repeat their authorization guards
because FAKE permits `--single-target`. Resume targets do not rebuild: packing
refuses an existing NuGet output directory and staging refuses an already sealed
artifact. Use a fresh build after a failed or partial signing attempt.

### Versions and metadata

The release-note major/minor and any prerelease suffix are preserved; the patch
is `Build.BuildId + PACKAGE_PATCH_OFFSET`. Git tags are not consulted. A manually
opted-in master run creates a version once during Build; Integration and Release
use that exact version and artifact. CI compilation passes the version to both
first-party DLLs, so signing inputs and artifacts are checked against it.

`msazure` build IDs are large (hundreds of millions) but still fit an unsigned
32-bit integer with the offset. Versions must stay above every version already
published for that major/minor; check nuget.org before the first release and set
a nonnegative `PACKAGE_PATCH_OFFSET` in `.pipelines/OneBranch.Official.yml` if
needed. Do not allow queue-time overrides of version or security variables.

## Dependency feed

`NuGet.config` clears inherited sources and selects only
`https://pkgs.dev.azure.com/avs-oss/Public/_packaging/OSS-FSharp-Consumption/nuget/v3/index.json`.
The feed's **sole upstream is public NuGet.org**; there is no client-side
NuGet.org fallback, credential material or `defaultPushSource`. Solution restore,
local tool restore and FSI `#r "nuget: ..."` resolution all use it. Do not add
`--source`, `--add-source` or FSI source overrides to bypass it.

Saved packages restore **anonymously**. Empty-cache solution restore, isolated
FSI resolution and tool-manifest restore all passed with authentication plugins
disabled and credential variables removed. Unsaved packages return 401.

When a dependency update adds a version not yet in the feed, a maintainer with
[Feed and Upstream Reader (Collaborator)][feed-permissions] on
`OSS-FSharp-Consumption` must restore it once to save it from the upstream before
CI can restore it. **CI identities get no Collaborator role**, and no pipeline
authenticates to the feed. Never run unreviewed PR code with credentials to
populate the feed.

Microsoft's [public-feed lifecycle guidance][public-feeds] says existing public
projects convert to private starting in **2027**, which ends anonymous feed
access. Owners must provide an approved anonymous-readable consumption path before
then, or leave fork builds blocked. Never solve it by sending credentials to
forks or falling back to NuGet.org.

This feed does not advertise a `VulnerabilityInfo` resource, so the absence of
advisory warnings is not evidence of a clean audit. Earlier builds reported
NU1902 (OpenTelemetry.Api) and NU1901 (transitive NuGet.Packaging/NuGet.Protocol)
advisories; they remain unresolved and need normal dependency review.

`build.fsx` pins its own references: FAKE **6.2.0**, Farmer **1.9.36**,
configuration JSON/binder **10.0.14**, StructuredLogger **2.2.291**. FSI resolves
them before any target runs, including in the checkout-free release job, using
the `NuGet.config` copied into the drop.

## Required administrator configuration (`msazure/One` official)

1. **Create the definition through Start Right.** In `msazure/One`, open Start
   Right and choose a governed pipeline for GitHub `Azure/DatatypeChannels.ASB`
   with classification **Production**. Check **"I'm creating a OneBranch
   pipeline"**, use folder `\Custom\Azure-Dedicated` and YAML
   `/.pipelines/OneBranch.Official.yml`, and save without running. Creating the
   GitHub webhook needs repository **Admin** (Maintain is not enough) or an
   approved admin-authorized GitHub connection.
2. **Integration connection (in place).** The integration stage reuses the
   existing msazure/One Azure Resource Manager connection `ADO-AVS-OSS-Access`
   ([workload identity federation][wif] to a user-assigned managed identity; no
   GitHub federation or stored secret). That identity holds
   [Azure Service Bus Data Owner][sb-roles] on the disposable Standard namespace
   `datatype-channels-ci` (resource group `datatype-channels-ci`, Central US) and
   nothing else beyond its existing subscription Reader role. The namespace has
   local (SAS) authentication disabled, so its FQDN is set directly in the YAML.
   The connection is authorized per pipeline; this definition must be on its list.
   It is shared with other AVS pipelines, so do not add branch-control or
   exclusive-lock checks to it; the integration stage's master-only condition and
   `check-trust` gate the login instead. `AzureCLI@2` signs in with isolated CLI
   configuration, and the tests' `DefaultAzureCredential` uses that session. The
   pipeline does not deploy namespaces, resource groups or role assignments.
3. **NuGet connection.** Create the external NuGet
   [service connection][nuget-connection] `DatatypeChannels-ASB-NuGetOrg` to
   `https://api.nuget.org/v3/index.json` with a
   [scoped API key][nuget-scoped-keys] owned by the `azure-fsharp-libs`
   organization, limited to this package and push of new versions only.
   nuget.org caps new keys at 30 days and its Trusted Publishing does not
   support Azure Pipelines, so create the key just before each release and
   update the connection with it. Normal master builds do not need the
   connection; only `publishPackage: true` runs reference it. Authorize it for
   this pipeline only.
4. **Production release approval.** Create the ADO environment
   `DatatypeChannels-ASB-Release` in msazure/One with an approval check. OneBranch
   applies environment approvals only because the release stage sets
   `ob_release_usedeploymentjob: true` and `ob_deploymentjob_environment`;
   `ob_release_environment: Production` alone does not add a human gate.
   Require independent maintainer approval and disallow self-approval.
5. **Permissions.** Restrict who can queue and edit the definition. Disable
   queue-time overrides of `PACKAGE_PATCH_OFFSET`. Existing tests share fixed
   queue names, so integration runs must not overlap: the master trigger batches
   CI runs; avoid queuing manual runs while one is in progress.
6. **GitHub branch protection.** Protect `master` and require at least one
   review. This must be in place before signing release branches.

Resources and branch policies are the security boundary, since PRs can modify
scripts and YAML. Do not enable a connection until its checks are in place, and
never treat a condition in contributor-editable YAML as an authorization boundary.

### PR/fork policy (`avs-oss/Public`)

Keep "Make secrets available to builds of forks" and "Make fork builds have the
same permissions as regular builds" disabled. Require a maintainer comment before
validating fork contributions. All PRs, including same-repository PRs, use only
the PR definition and its pools; trusted tests run only on master. Limit job
token scope and repository access: "credential-free" means no application,
Azure, signing or publishing secrets, not that ADO builds without its own
restricted job token. Do not switch to `pull_request_target`.

## Validation still needed

None of the following has been proven yet:

- **First official run, without publishing:**
  - OneBranch accepts a GitHub self repository for this pipeline.
  - Network isolation on the Windows OneBranch containers allows the `avs-oss`
    feed and `builds.dotnet.microsoft.com`.
  - Azure CLI is available in the Windows container.
  - DLL signing with `external_distribution` yields a `CN=Microsoft Corporation`
    signer and leaves the strong name unchanged.
  - The `CP-401405` NuGet signature passes `dotnet nuget verify`.
  - Release-job FSI dependency restore works with a cold cache.
  - nuget.org may require [registering the signing certificate][nuget-register-cert]
    before it accepts the signed package.
- **First Linux ARM64 PR run:** FSI and FAKE on arm64, and the contract check
  that expects `dotnet nuget verify` to reject an unsigned fixture with NU3004
  on Linux.

## Cutover and release procedure

1. Review the PR and the administrator setup independently. Keep the removed
   GitHub federation removed. `initCI` remains retired and fails closed; local
   `init` is developer provisioning, not a CI step.
2. Create and configure the official definition as above. Delete the disabled
   `msazure/One` PR definition (487767) and its leftover GitHub webhook.
3. Run the PR definition on the Linux ARM64 pool. Then run the official pipeline
   on master with `publishPackage: false`. Confirm signer subjects, NuGet
   verification, a nonempty passing TRX, package metadata and version. Test
   approval rejection or cancellation without publishing.
4. Replace the old GitHub required status check with the real Azure Pipelines
   check only after it has appeared successfully. Remove obsolete GitHub
   environment secrets. Add an ADO badge only after the pipeline identity is known.
   `.github/dependabot.yml` is unchanged.
5. For a separately authorized release, queue **only the official definition**
   on `refs/heads/master` with `publishPackage: true`. Inspect the computed
   version, package hash, integration results and signatures before approving.
   Automatic pushes, tag runs, default manual runs, PRs and failed tests never
   publish. No release is requested or executed by this migration.

## Local checks and limits

With the required SDK preinstalled:

```powershell
$env:CHECK_DIRECTORY = "$env:TEMP/asb-contracts"
dotnet fsi build.fsx -t check
dotnet fsi build.fsx --list
dotnet fsi build.fsx -t graph ci integration publish
git diff --check
```

The contract checks load the **actual** build script and execute the exact
artifact-hosted entrypoint for help, listing, graph export and denial paths. They
cover authorization predicates, versioning, package identity, result gates, the
template selection of both entrypoints, credential scope, exact FAKE dependency
closures and `--single-target` guard regressions. Unsigned and forged packages
are rejected by the real `dotnet nuget verify --all` (NU3004) and, on Windows,
by the real Authenticode check. They do not execute Azure YAML or validate
configured permissions. `dotnet test` is **not** an offline check: the test
assembly contacts Azure during discovery.

Current evidence (Windows):

- `dotnet fsi build.fsx -t check` passed **279 checks** with status Ok.
- The previous contract suite failed against the new YAML with
  `FAIL: official build has native DLL and NuGet signing boundaries`, before the
  checks were updated for OneBranch.
- A signer probe accepted a Microsoft Corporation-signed DLL and rejected both a
  `CN=.NET`-signed DLL and an unsigned DLL.

No pipeline was queued, no Azure tests ran, nothing was signed and no package
was published as part of this change.

## Authoritative references

- [1ES template repository](https://dev.azure.com/msazure/1ESPipelineTemplates/_git/1ESPipelineTemplates)
  (PR validation only; the YAML tracks the `release` tag)
- [GitHub triggers and fork security](https://learn.microsoft.com/en-us/azure/devops/pipelines/repos/github)
- [UseDotNet@2](https://learn.microsoft.com/en-us/azure/devops/pipelines/tasks/reference/use-dotnet-v2)
- [AzureCLI@2 inputs](https://learn.microsoft.com/en-us/azure/devops/pipelines/tasks/reference/azure-cli-v2)
- [DotNetCoreCLI@2](https://learn.microsoft.com/en-us/azure/devops/pipelines/tasks/reference/dotnet-core-cli-v2)
- [Approvals, branch controls and resource checks](https://learn.microsoft.com/en-us/azure/devops/pipelines/process/approvals)
- [Pipeline artifact handoff](https://learn.microsoft.com/en-us/azure/devops/pipelines/artifacts/pipeline-artifacts)
- [PublishTestResults@2 failure controls](https://learn.microsoft.com/en-us/azure/devops/pipelines/tasks/reference/publish-test-results-v2)
- [VSTest command](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-vstest)

[feed-permissions]: https://learn.microsoft.com/en-us/azure/devops/artifacts/feeds/feed-permissions?view=azure-devops#feed-roles-and-permissions
[public-feeds]: https://learn.microsoft.com/en-us/azure/devops/artifacts/concepts/feeds?view=azure-devops
[wif]: https://learn.microsoft.com/en-us/azure/devops/pipelines/release/configure-workload-identity?view=azure-devops
[sb-roles]: https://learn.microsoft.com/en-us/azure/service-bus-messaging/authenticate-application
[nuget-connection]: https://learn.microsoft.com/en-us/azure/devops/pipelines/library/service-endpoints?view=azure-devops#nuget-service-connection
[nuget-scoped-keys]: https://learn.microsoft.com/en-us/nuget/nuget-org/scoped-api-keys
[nuget-register-cert]: https://learn.microsoft.com/en-us/nuget/create-packages/sign-a-package#register-the-certificate-on-nugetorg
