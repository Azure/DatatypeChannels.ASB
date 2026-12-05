# Azure Pipelines build and release

CI and release run on Azure Pipelines. GitHub federation to the Corp tenant has
been removed. **Do not recreate the GitHub federated credentials**, restore
`AZURE_CREDENTIALS`, or add a client secret as a workaround.

This repository supplies YAML and scripts. Administrators own the definitions,
pools, connections and approvals described below. Those resources are the
security boundary, because a PR can change any YAML or script in this repository.

## Three pipelines

| Pipeline | Host and definition | YAML | Template | Credentials |
|---|---|---|---|---|
| PR validation | `avs-oss/Public`, `DatatypeChannels.ASB-PR` (ID 10) | `/.pipelines/azure-pipelines-pr.yml` (stage in `/.pipelines/build.yml`) | `v1/1ES.Unofficial.PipelineTemplate.yml@1esPipelines` | None |
| Preview | `avs-oss/Public`, `DatatypeChannels.ASB-Preview` (to be created) | `/.pipelines/azure-pipelines-preview.yml` | `v1/1ES.Official.PipelineTemplate.yml@1esPipelines` | `Scripting Metadata` (Service Bus tests, preview feed push) |
| Official promotion | `msazure/One`, `DatatypeChannels.ASB` (ID 491748) | `/.pipelines/OneBranch.Official.yml` | `v2/OneBranch.Official.CrossPlat.yml@templates` | `ADO-AVS-OSS-Access` (read the preview run), OneBranch signing, `DatatypeChannels-ASB-NuGetOrg` |

The flow is one way. A master push builds and tests a preview in `avs-oss`. A
maintainer then promotes one chosen preview run in `msazure`. Promotion signs
that exact package and, after approval, pushes it to nuget.org.

The 1ES entrypoints use the repository alias `1esPipelines`
(`1ESPipelineTemplates/1ESPipelineTemplates`, `refs/tags/release`). The official
entrypoint uses the alias `templates` (`OneBranch.Pipelines/GovernedTemplates`,
`refs/heads/main`) with `release.category: NonAzure`. The PR definition never
supplies an artifact to the other pipelines, and there is no pipeline-completion
trigger. Do not authorize the PR definition for any connection, feed or
environment.

The earlier `avs-oss/Public` official definition (ID 11) and the earlier
in-build signing official pipeline no longer exist. Do not recreate them.

## Behavior

| Invocation | Build/package | Service Bus tests | Signing | Publication |
|---|---|---|---|---|
| PR targeting master (PR definition) | Yes, unsigned, no credentials | No | No | Never |
| Draft PR | Not automatically | No | No | Never |
| Master push (preview) | Yes, `X.Y.N-preview` | Yes | No | Preview feed, after tests pass |
| Manual master run (preview) | Same as master push | Yes | No | Preview feed, after tests pass |
| Tag push or non-master branch (preview) | Stages skipped | No | No | Never |
| Manual master run (promotion), approval rejected | No rebuild; repack only | No | Yes | Never; sign and stage only |
| Manual master run (promotion), approval granted | No rebuild; repack only | No | Yes | nuget.org |

`build.fsx` is the single entrypoint for local and pipeline orchestration. It
uses the existing FAKE target engine. The YAML files stay separate trust
boundaries. PR packages are **untested, unsigned candidates**. Preview packages
are tested but unsigned. Only promoted packages are signed and releasable.

## PR validation (`avs-oss/Public`, definition 10)

The single Build job checks out the repository, runs `UseDotNet@2` with
`useGlobalJson: true`, then `dotnet fsi build.fsx -t ci`. There are no
credentials, no signing, no `NuGetAuthenticate` and no Azure login. The job
declares `templateContext.outputs` with `output: pipelineArtifact` (artifact
`drop`), so 1ES controls output scanning. Restore is anonymous from
`OSS-FSharp-Consumption`.

Pools are nonsecret definition variables, with queue-time overrides disabled:

| Purpose | Variables | Current value | `os` |
|---|---|---|---|
| Build job | `PR_POOL_NAME`, `PR_POOL_IMAGE` | `avs-management-1es-arm64-pool-westus2`, `avs-management-azure-linux-3-arm64-1es-image-westus2` | `linux` |
| Source analysis | `PR_SOURCE_ANALYSIS_POOL_NAME`, `PR_SOURCE_ANALYSIS_POOL_IMAGE` | `avs-management-1es-hosted-pool`, `avs-management-windows-2025-1es-image` | `windows` |

The build runs on **Azure Linux 3 ARM64**, because the shared Ubuntu build
compute is being retired and open-source builds must use the Azure Linux pool.
Source analysis stays on Windows. The definition uses the GitHub OAuth
connection `DatatypeChannels-ASB-GitHub`, authorized only for the PR and preview
definitions. These pools are shared with other AVS projects and rely on 1ES
ephemeral agents for isolation. An image is an identifier available **in that
pool**, not an arbitrary `vmImage` label. ADO pools are organization-scoped, so
`avs-oss` pools cannot serve a definition in `msazure/One`.

**GitHub connection:** the Azure Pipelines GitHub App is not mapped to `avs-oss`
for this repository, so app events never reach it. Both `avs-oss` definitions
therefore use an OAuth connection. Saving a definition with it (needs repository
admin) creates the `push`, `pull_request` and `issue_comment` webhooks that
trigger runs. GitHub shows commit statuses rather than Checks, and triggers stop
if the authorizing account loses access. If the app is ever mapped to `avs-oss`,
switch both definitions back to the app connection `Public` and delete the
webhooks.

## Preview (`avs-oss/Public`, `DatatypeChannels.ASB-Preview`)

The preview YAML triggers on master pushes (batched) and has `pr: none`. Both
stages also require repository `Azure/DatatypeChannels.ASB`, branch
`refs/heads/master` and reason `IndividualCI`, `BatchedCI` or `Manual`. The
build job uses the same ARM64 pool and Windows source analysis pool as PR
validation, set directly in the YAML.

1. **build**: checkout, `UseDotNet@2`, then `build.fsx -t preview`. This runs the
   offline checks and the CI build, compiles assemblies as `X.Y.N`, and packs
   package version `X.Y.N-preview` without rebuilding. The drop is published as
   pipeline artifact `drop`.
2. **integration** (`lockBehavior: sequential`):
   - Checkout with `fetchDepth: 0`, then `UseDotNet@2`.
   - `sudo dnf install -y azure-cli`. This is an owner-approved runtime install
     from the Azure Linux repository, the same as AVS.Management. The ARM64 image
     has no Azure CLI.
   - `build.fsx -t check-trust` (master ancestry, before any Azure login).
   - `AzureCLI@2` with the connection `Scripting Metadata` runs
     `build.fsx -t preview-integration`. It verifies the unsigned preview drop,
     then tests it against `datatype-channels-ci.servicebus.windows.net`. The
     namespace FQDN is set in the step environment in the YAML, not as a pipeline
     variable. It is not a secret, because the namespace accepts Entra ID only.
     The step sets `AZURE_TOKEN_CREDENTIALS: AzureCliCredential` so the tests'
     `DefaultAzureCredential` uses only that CLI login. Without it, the 1ES
     agent's own managed identity (another tenant) is tried first and Service Bus
     rejects its token with `401 InvalidIssuer`.
   - `PublishTestResults@2`. Missing results, zero tests, failed tests or skipped
     tests fail the stage.
   - `AzureCLI@2` with `Scripting Metadata` runs `build.fsx -t preview-publish`.
     It pushes the tested preview to the feed in the YAML variable
     `PREVIEW_FEED`.

`PREVIEW_FEED` is the `avs-oss/Public` feed `OSS-FSharp-Preview`
(`https://pkgs.dev.azure.com/avs-oss/Public/_packaging/OSS-FSharp-Preview/nuget/v3/index.json`),
which holds preview builds of AVS open-source F# libraries. It has no upstream
sources. Only the `ADO-AVS-OSS-Access` (`Scripting Metadata`) identity can push;
org users can read, and the public project allows anonymous read. Changing the
feed means changing only this one variable. `preview-publish` accepts only an
`avs-oss` Azure Artifacts NuGet v3 URL.

The push uses a short-lived Entra token for the `Scripting Metadata` identity.
The token goes into a temporary `NuGet.config` that is deleted after the push.
It is never written to the repository or passed on the command line, and the
pipeline does not use the shared project build identity to push.

`Scripting Metadata` uses [workload identity federation][wif] to the same
user-assigned managed identity as the `msazure` connection `ADO-AVS-OSS-Access`.
That identity holds [Azure Service Bus Data Owner][sb-roles] on the
`datatype-channels-ci` namespace only. The namespace has local (SAS)
authentication disabled. `AzureCLI@2` signs in with isolated CLI configuration,
and the tests' `DefaultAzureCredential` uses that session. The pipeline does not
deploy namespaces, resource groups or role assignments.

## Official promotion (`msazure/One`, definition 491748)

The definition `DatatypeChannels.ASB` lives in `\Custom\Azure-Dedicated`. It was
created through Start Right as a OneBranch pipeline with a GitHub OAuth webhook.
The YAML has `trigger: none` and `pr: none`. Run it manually on master with one
parameter, `previewRunId`: the `avs-oss` preview run ID to promote. It defaults to
`0` (not set) so Azure DevOps can show the trigger and run views; `promote-fetch`
rejects `0`. Every run signs and stages the package, then waits for release
approval. Rejecting the approval is a dry run.

Every stage also requires repository `Azure/DatatypeChannels.ASB`, reason
`Manual` and `refs/heads/master`.

### Build job (Windows OneBranch container)

1. `UseDotNet@2`.
2. `AzureCLI@2` with `ADO-AVS-OSS-Access` gets an Azure DevOps token, then runs
   `build.fsx -t promote-fetch`. It checks that the `avs-oss` run is from
   definition `DatatypeChannels.ASB-Preview`, repository
   `Azure/DatatypeChannels.ASB`, branch master, is completed and succeeded, and
   has reason CI or manual. It then downloads that run's `drop` artifact. It
   does not read the feed. It checks the package hash, identity and version and
   that the package is unsigned, writes `promotion.json`, and stages the
   first-party DLL in `out\drop.signing` for signing.
3. `onebranch.pipeline.signing@1` with `signing_profile: external_distribution`
   signs the DLL.
4. `build.fsx -t promote-pack` verifies the DLL's Authenticode signer is
   `CN=Microsoft Corporation` and repacks the preview package. Only the version
   (in the nuspec and the `.psmdcp` core properties) and the DLL change.
5. `onebranch.pipeline.signing@1` with `cp_code: CP-401405` signs the nupkg.
6. `build.fsx -t promote-stage` verifies both signatures, asserts that nothing
   else changed from the preview, and writes `package.sha256`.

`ob_outputDirectory` is `out\drop`, published by OneBranch as artifact
`drop_build_build`. Signing inputs stay in the sibling `out\drop.signing`,
outside the uploaded artifact. The drop carries `build.fsx`, `global.json`,
`NuGet.config`, `RELEASE_NOTES.md`, `promotion.json` and `package.sha256`
alongside `nuget/`.

There is no rebuild and no second integration run. Integration already gated the
preview. Promotion changes only signatures and the version, and every other byte
is asserted identical to the tested preview.

### Release stage

The stage is a OneBranch deployment job on the ADO environment
`DatatypeChannels-ASB-Release`. It sets `ob_release_environment: Production`,
`ob_release_usedeploymentjob: true` and `ob_deploymentjob_environment`. It uses a
`type: release`, `os: windows` pool and receives `drop_build_build` through a
governed `templateContext.inputs` `pipelineArtifact`. It runs `UseDotNet@2` from
the drop's `global.json`, then `build.fsx -t publish`, then `DotNetCoreCLI@2`
`push` with `nuGetFeedType: external` and `publishFeedCredentials:
DatatypeChannels-ASB-NuGetOrg`.

`build.fsx -t publish` reads the version from `promotion.json`, checks the
package against `package.sha256`, and verifies both signatures. It does not push:
the native `DotNetCoreCLI@2` task owns the NuGet credential. `publish-check`
requires a manual master run and `RELEASE_REQUESTED=true`, which only the gated
release job maps. That is a consistency check, not an approval mechanism. No
duplicate-skip option hides publication errors. Repeating a successful publish
fails on nuget.org, so inspect the existing package before retrying.

### Signature checks

Signature checks are real, not markers. `promote-pack`, `promote-stage` and
`publish` verify the first-party DLL with Windows PowerShell's
`Get-AuthenticodeSignature`. The signature must be valid, embedded, timestamped
and issued to a subject starting with `CN=Microsoft Corporation,`. This catches a
mistyped OneBranch profile, which would otherwise fall back to a different
signer. Packages are checked with `dotnet nuget verify --all`. Only the
first-party DLL is signed. Third-party dependencies are never re-signed.

There is no ESRP registration, ESRP connection or ESRP variable, no
`NuGetAuthenticate`, no restore service connection and no release variable group.

All three pipelines include owner-approved runtime SDK downloads: `UseDotNet@2`
fetches the `global.json`-pinned SDK (**10.0.403/latestPatch**) from
`builds.dotnet.microsoft.com`, because the images have no .NET.

## Targets

All targets have descriptions in FAKE's listing. Introspection does not load
release notes or settings, look up secrets, authenticate, provision, publish, or
run any inspected target bodies.

```powershell
dotnet fsi build.fsx -- --help
dotnet fsi build.fsx --list
dotnet fsi build.fsx -t graph ci preview preview-integration preview-publish promote-fetch promote-pack promote-stage publish test
dotnet fsi build.fsx --write-info "$env:TEMP/asb-targets.json"
```

| Target | Dependency graph and behavior |
|---|---|
| `check` | Offline contract checks only; requires external scratch `CHECK_DIRECTORY` |
| `ci` | `ci-preflight` and `check` → `ci-meta` → `ci-restore` → `ci-build` → `ci-package` → `ci-stage` → `ci`; unsigned `X.Y.N`, no credentials |
| `preview` | `preview-preflight`, then the `ci-build` closure (including checks) → `preview-package` → `preview-stage` → `preview`; no credentials |
| `check-trust` | Trusted repository, master, reason and Git ancestry; run before Azure login |
| `preview-integration` | `check-trust` → `preview-integration`; verifies the drop, then runs the Service Bus tests; no build or pack |
| `preview-publish` | `check-trust` → `preview-publish`; needs `PREVIEW_FEED` and `PREVIEW_FEED_TOKEN` |
| `promote-fetch` | Standalone; Windows, manual master run; needs `PREVIEW_RUN_ID` and `AVS_OSS_TOKEN` |
| `promote-pack` | Standalone resume after DLL signing; never builds |
| `promote-stage` | Standalone resume after NuGet signing; seals the artifact |
| `publish` | `publish-check` → `publish`; **no checkout, Git, clean, restore, build, pack, live tests or push** |
| `release` | Alias depending only on `publish` |
| Local `test` (default) | `clean` → `restore` → `meta` → `build` → `test`; **contacts Azure** |
| Local `package` | Local build graph → `package`; development output, not release input |
| Local `init` | Explicit developer provisioning only; never a dependency of CI or introspection |

Privileged target bodies repeat their authorization guards, because FAKE permits
`--single-target`. Resume targets do not rebuild: `promote-pack` refuses an
existing NuGet output directory and `promote-stage` refuses an already sealed
artifact. After a failed or partial signing attempt, start a fresh promotion run.

### Versions

The `RELEASE_NOTES.md` heading supplies major and minor, and must be numeric
(`X.Y.Z`, no prerelease suffix) for preview and promotion. The patch `N` is the
preview run's `Build.BuildId + PACKAGE_PATCH_OFFSET` and must be at most 65534,
the assembly version limit. Git tags are not consulted.

The preview compiles assemblies as `X.Y.N` and packs `X.Y.N-preview`. Promotion
strips `-preview`, so the released package is `X.Y.N` with the same assembly
version. The promotion run's own build ID is never used.

Versions must stay above every version already published for that major and
minor. Check nuget.org before the first release and, if needed, set a
nonnegative `PACKAGE_PATCH_OFFSET` in `.pipelines/azure-pipelines-preview.yml`.
Do not allow queue-time overrides of version or security variables.

## Dependency feed

`NuGet.config` clears inherited sources and selects only
`https://pkgs.dev.azure.com/avs-oss/Public/_packaging/OSS-FSharp-Consumption/nuget/v3/index.json`.
The feed's **sole upstream is public NuGet.org**. There is no client-side
NuGet.org fallback, credential material or `defaultPushSource`. Solution restore,
local tool restore and FSI `#r "nuget: ..."` resolution all use it. Do not add
`--source`, `--add-source` or FSI source overrides to bypass it. The preview
push uses its own temporary config and does not change this file.

Saved packages restore **anonymously**. Empty-cache solution restore, isolated
FSI resolution and tool-manifest restore all passed with authentication plugins
disabled and credential variables removed. Unsaved packages return 401.

When a dependency update adds a version not yet in the feed, a maintainer with
[Feed and Upstream Reader (Collaborator)][feed-permissions] on
`OSS-FSharp-Consumption` must restore it once to save it from the upstream before
CI can restore it. **CI identities get no Collaborator role**, and no pipeline
authenticates to this feed. Never run unreviewed PR code with credentials to
populate the feed.

Microsoft's [public-feed lifecycle guidance][public-feeds] says existing public
projects convert to private starting in **2027**, which ends anonymous feed
access. Owners must provide an approved anonymous-readable consumption path before
then, or leave fork builds blocked. Never solve it by sending credentials to
forks or falling back to NuGet.org.

This feed does not advertise a `VulnerabilityInfo` resource, so the absence of
advisory warnings is not evidence of a clean audit. Earlier builds reported
NU1902 (OpenTelemetry.Api) and NU1901 (transitive NuGet.Packaging/NuGet.Protocol)
advisories. They remain unresolved and need normal dependency review.

`build.fsx` pins its own references: FAKE **6.2.0**, Farmer **1.9.36**,
configuration JSON/binder **10.0.14**, StructuredLogger **2.2.291**. FSI resolves
them before any target runs, including in the checkout-free release job, using
the `NuGet.config` copied into the drop.

## Administrator setup

### Preview definition (`avs-oss/Public`)

1. Create a definition named exactly `DatatypeChannels.ASB-Preview` for GitHub
   `Azure/DatatypeChannels.ASB` with YAML `/.pipelines/azure-pipelines-preview.yml`,
   using the OAuth connection `DatatypeChannels-ASB-GitHub` (see PR validation).
   The name matters: `promote-fetch`
   rejects runs from any other definition.
2. Authorize the ARM64 pool, the Windows source analysis pool and the
   `Scripting Metadata` connection for **this definition only**. Never authorize
   them for the PR definition.
3. The `Scripting Metadata` identity (`ADO-AVS-OSS-Access`) is a Contributor on
   `OSS-FSharp-Preview` (in place).
4. Do **not** grant the project build service write access to the feed. PR jobs
   share that identity.
5. Restrict who can queue and edit the definition. Do not make
   `PACKAGE_PATCH_OFFSET` or `PREVIEW_FEED` settable at queue time. Existing tests share fixed queue
   names, so integration runs must not overlap. The master trigger batches runs
   and the integration stage locks sequentially; avoid queuing manual runs while
   one is in progress.

### Official definition (`msazure/One`, 491748)

1. **Definition (done).** Created through Start Right in `\Custom\Azure-Dedicated`
   as a OneBranch pipeline, YAML `/.pipelines/OneBranch.Official.yml`, with a
   GitHub OAuth webhook.
2. **Preview access.** The definition uses the shared Azure Resource Manager
   connection `ADO-AVS-OSS-Access` ([workload identity federation][wif], no
   stored secret) only to get a token that reads the preview run and its `drop`
   artifact in `avs-oss/Public`. The connection is authorized per pipeline, so
   this definition must be on its list. It is shared with other AVS pipelines,
   so do not add branch-control or exclusive-lock checks to it. The stage
   conditions and `promote-fetch` checks gate its use.
3. **NuGet connection.** The external NuGet [service connection][nuget-connection]
   `DatatypeChannels-ASB-NuGetOrg` points to `https://api.nuget.org/v3/index.json`.
   It is authorized for definition 491748 only. Only the approved release stage
   uses it.
4. **Release approval.** The ADO environment `DatatypeChannels-ASB-Release` has an
   approval check: approvers Eugene Tolmachev and Lara Bailen Boluda, one approval
   required, the requester cannot approve, 3-day timeout. OneBranch applies
   environment approvals only because the release stage is a deployment job;
   `ob_release_environment: Production` alone adds no human gate.
5. **Permissions.** Restrict who can queue and edit the definition. Do not allow
   queue-time overrides of variables.
6. **GitHub branch protection.** Protect `master` and require at least one review.

### nuget.org

The package is owned by the nuget.org organization `azure-fsharp-libs`.

- nuget.org caps API keys at 30 days, and its Trusted Publishing does not
  support Azure Pipelines. Just before a release, create a
  [scoped API key][nuget-scoped-keys] limited to push new versions of
  `DatatypeChannels.ASB`, and update `DatatypeChannels-ASB-NuGetOrg` with it.
- Before the first signed push, [register the Microsoft signing
  certificate][nuget-register-cert] on `azure-fsharp-libs`. Take it from the
  first promoted package. Once a certificate is registered, nuget.org rejects
  packages that are not signed with a registered certificate.

### PR and fork policy (`avs-oss/Public`)

Keep "Make secrets available to builds of forks" and "Make fork builds have the
same permissions as regular builds" disabled. Require a maintainer comment before
validating fork contributions. All PRs, including same-repository PRs, use only
the PR definition and its pools. Trusted tests run only in the preview pipeline
on master. Limit job token scope and repository access. "Credential-free" means
no application, Azure, signing or publishing secrets, not that ADO builds
without its own restricted job token. Do not switch to `pull_request_target`.

Never treat a condition in contributor-editable YAML as an authorization
boundary. Do not enable a connection until its checks are in place.

## Release procedure

1. Merge the change to master.
2. The preview pipeline runs, tests and publishes `3.1.N-preview` to the preview
   feed.
3. If you want, try the preview from the preview feed.
4. Queue definition 491748 on master with `previewRunId` set to the `avs-oss`
   preview run ID. When the release stage asks for approval, check the build
   stage's signer subjects, computed version and package hash first.
5. If the nuget.org key has expired, create a new scoped key and update
   `DatatypeChannels-ASB-NuGetOrg`.
6. Approve the release stage, or reject it to stop without publishing.

Automatic pushes, tag runs, unapproved promotion runs, PRs and failed tests
never publish to nuget.org.

## Cutover and cleanup

- Optional: if the Azure Pipelines GitHub App is mapped to `avs-oss/Public` for
  this repository, move both definitions back to the app connection.
- Remove GitHub Actions from the CodeQL default setup (needs repository admin).
- Delete the old GitHub secrets `CLIENT_ID`, `TENANT_ID`, `SUBSCRIPTION_ID` and
  `NUGET_REPO_KEY`, and the GitHub environments `build` and `release`.
- Delete the disabled `msazure/One` definition 487767 and its leftover GitHub
  webhook.
- Link definition 491748 to the AVS Service Tree service (Production).
- Replace the old GitHub required status check with the Azure Pipelines check
  only after it has appeared successfully. Add an ADO badge only after the
  pipeline identity is known. `.github/dependabot.yml` is unchanged.

`initCI` remains retired and fails closed. Local `init` is developer
provisioning, not a CI step.

## Validation status

Verified:

- PR runs 1442 and 1443 passed on the Azure Linux 3 ARM64 pool.
- `dotnet fsi build.fsx -t check` passed **493 checks** locally.
- An offline preview to promotion repack round trip passed.

Not yet verified:

- Any run of the preview pipeline.
- Azure CLI install and `AzureCLI@2` on the ARM64 pool for this repository.
- The token push to the preview feed.
- Promotion against a real preview run.
- OneBranch signing: `external_distribution` giving a `CN=Microsoft Corporation`
  signer with the strong name unchanged, and `CP-401405` passing
  `dotnet nuget verify`.
- The nuget.org push.

Known warnings:

- The 1ES secret scanning tool is x64 only and does not run on the ARM64 pool.
- The CodeQL "actions" check fails because the GitHub workflows were removed.

## Local checks and limits

With the required SDK preinstalled:

```powershell
$env:CHECK_DIRECTORY = "$env:TEMP/asb-contracts"
dotnet fsi build.fsx -t check
dotnet fsi build.fsx --list
dotnet fsi build.fsx -t graph ci preview preview-integration promote-fetch publish
git diff --check
```

The contract checks load the **actual** build script and run the exact
artifact-hosted entrypoint for help, listing, graph export and denial paths. They
cover authorization predicates, versioning, package identity, preview run
validation, promotion repacking, result gates, the template selection of the
entrypoints, credential scope, exact FAKE dependency closures and
`--single-target` guard regressions. Unsigned and forged packages are rejected by
the real `dotnet nuget verify --all` (NU3004) and, on Windows, by the real
Authenticode check. The checks do not execute Azure YAML or validate configured
permissions. `dotnet test` is **not** an offline check: the test assembly
contacts Azure during discovery.

## Authoritative references

- [1ES template repository](https://dev.azure.com/msazure/1ESPipelineTemplates/_git/1ESPipelineTemplates)
  (PR and preview; the YAML tracks the `release` tag)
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
