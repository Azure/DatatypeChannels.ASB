#!/usr/bin/env -S dotnet fsi
// Preseed these existing build dependencies through NuGet.config on every agent image.
#r "nuget: Fake.Core.Target, 6.2.0"
#r "nuget: Fake.IO.FileSystem, 6.2.0"
#r "nuget: Fake.DotNet.Cli, 6.2.0"
#r "nuget: Fake.Core.ReleaseNotes, 6.2.0"
#r "nuget: Fake.Tools.Git, 6.2.0"
#r "nuget: Farmer, 1.9.36"
#r "nuget: Microsoft.Extensions.Configuration.Json, 10.0.14"
#r "nuget: Microsoft.Extensions.Configuration.Binder, 10.0.14"
#r "nuget: MSBuild.StructuredLogger, 2.2.291"

open Fake.Core
open Fake.Core.TargetOperators
open Fake.DotNet
open Fake.IO
open Fake.IO.Globbing.Operators
open Fake.Tools
open System
open Farmer
open Farmer.Arm
open Farmer.Builders

let gitName = "DatatypeChannels.ASB"
let gitOwner = "Azure"
let gitHome = sprintf "https://github.com/%s" gitOwner
let gitIO = sprintf "https://%s.github.io/%s" gitOwner gitName

let gitRepo = sprintf "git@github.com:%s/%s.git" gitOwner gitName
let gitContent = sprintf "https://raw.githubusercontent.com/%s/%s" gitOwner gitName

let root = System.IO.Path.GetFullPath __SOURCE_DIRECTORY__
let release = lazy (ReleaseNotes.load (System.IO.Path.Combine(root, "RELEASE_NOTES.md")))
let ver = lazy (
    match Environment.environVarOrNone "BUILD_NUMBER" with
    | Some n -> { release.Value.SemVer with Patch = uint32 n; Original = None }
    | _ -> SemVer.parse "0.0.0")

// Loading the real target definitions for contract tests must not run the default.
let isEntryPoint =
    System.IO.Path.GetFullPath fsi.CommandLineArgs[0] = System.IO.Path.Combine(root, __SOURCE_FILE__)
(if isEntryPoint then fsi.CommandLineArgs |> Array.skip 1 else [||])
|> Array.toList
|> Context.FakeExecutionContext.Create false __SOURCE_FILE__
|> Context.RuntimeContext.Fake
|> Context.setExecutionContext

[<AutoOpen>]
module Shell =
    let sh cmd args cwd = 
        Shell.Exec (cmd,args,cwd)
        |> function 0 -> () | code -> failwithf "%s %s (in %s) exited with code: %d" cmd args cwd code

    let psh cmd args cwd parse = 
        CreateProcess.fromRawCommandLine cmd args
        |> CreateProcess.withWorkingDirectory cwd
        |> CreateProcess.redirectOutput
        |> CreateProcess.ensureExitCode
        |> CreateProcess.map parse
        |> Proc.run

    module Parse =
        let plain r = String.trimChars [|' '; '\n'|] r.Result.Output

module Az =
    let query args =
        psh (if OperatingSystem.IsWindows() then "cmd.exe" else "az")
            (if OperatingSystem.IsWindows() then $"/c az.cmd {args}" else args)
    let currentUserId () =
        query "ad signed-in-user show --query id -o tsv" "." (Parse.plain >> Guid)

module Settings =
    open Microsoft.Extensions.Configuration
    let [<Literal>] TestSettingsJson = "tests/DatatypeChannels.ASB.Tests/local.settings.json"
    type [<CLIMutable>] TestSettings = { ServiceBus: string }

    let testSettings = 
        lazy
            let config = ConfigurationBuilder().AddJsonFile((Path.getFullName ".", TestSettingsJson) ||> Path.combine, false).Build()
            let testSettings = { ServiceBus = "" }
            config.Bind testSettings
            testSettings

module ARM = // workaround for https://github.com/dotnet/fsharp/issues/6434
    let AzureServiceBusDataOwner = Guid "090c5cfd-751d-490a-894a-3ce6f1109419"

    let roleAssingment scope principalType assignmentId principalId roleDefinitionId dependsOn =
        {| apiVersion = "2020-04-01-preview"
           ``type`` = "Microsoft.Authorization/roleAssignments"
           name = string assignmentId
           scope = scope
           properties = 
               {| roleDefinitionId = sprintf "[resourceId('Microsoft.Authorization/roleDefinitions','%O')]" roleDefinitionId
                  principalType = principalType
                  principalId = principalId |}
           dependsOn = [| dependsOn |] |}

    let init (principalId, principalType) loc rg ns =
        let sb = serviceBus {
            name ns
            sku ServiceBus.Sku.Standard
        }
        let sbDataOwner = 
            roleAssingment (sprintf "[concat('Microsoft.ServiceBus/namespaces', '/', '%s')]" sb.Name.Value)
                           principalType
                           (sprintf "[guid(resourceGroup().id, '%O', '%O')]" principalId AzureServiceBusDataOwner)
                           (string principalId)
                           AzureServiceBusDataOwner
                           ((ResourceId.create (ServiceBus.namespaces, sb.Name)).Eval())
            |> Resource.ofObj
        let deployment = arm {
            location loc
            add_resource sb
            add_resource sbDataOwner
        }
        deployment |> Deploy.execute rg [] |> ignore

        printfn "Deployed, generating local settings..."
        [ sprintf """{ "ServiceBus": "%s.servicebus.windows.net" }""" sb.Name.Value ]
        |> File.write false Settings.TestSettingsJson

module Pipeline =
    open System.Diagnostics
    open System.Globalization
    open System.IO
    open System.IO.Compression
    open System.Net
    open System.Net.Http
    open System.Net.Http.Headers
    open System.Security.Cryptography
    open System.Text
    open System.Text.Json
    open System.Text.RegularExpressions
    open System.Xml.Linq

    let [<Literal>] Repository = "Azure/DatatypeChannels.ASB"
    let [<Literal>] Master = "refs/heads/master"
    let [<Literal>] PackageId = "DatatypeChannels.ASB"
    let [<Literal>] LibraryName = "DatatypeChannels.ASB.dll"
    let [<Literal>] LibraryEntry = "lib/net10.0/DatatypeChannels.ASB.dll"
    let [<Literal>] NuspecEntry = "DatatypeChannels.ASB.nuspec"
    let [<Literal>] SignatureEntry = ".signature.p7s"
    let [<Literal>] PreviewSuffix = "-preview"
    let [<Literal>] PreviewDefinition = "DatatypeChannels.ASB-Preview"
    let previewBuilds = "https://dev.azure.com/avs-oss/Public/_apis/build/builds"

    let canTest repository reason branch =
        repository = Repository
        && List.contains reason ["IndividualCI"; "BatchedCI"; "Manual"]
        && branch = Master

    let canPromote repository reason branch =
        canTest repository reason branch && reason = "Manual"

    let canRelease repository reason branch requested =
        canPromote repository reason branch
        && String.Equals(requested, "true", StringComparison.OrdinalIgnoreCase)

    let required name =
        match System.Environment.GetEnvironmentVariable name with
        | value when String.IsNullOrWhiteSpace value
                     || value.Contains("$(") || value.Contains("${{") || value.Contains("$[") ->
            failwithf "Configure %s before running this operation." name
        | value -> value

    let unsigned name (value: string) =
        match UInt32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, number -> number
        | _ -> failwithf "%s must be an unsigned 32-bit integer." name

    let releaseHeading (notes: string) =
        let version = Regex.Match(notes, @"(?m)^### ([0-9]+)\.([0-9]+)\.[0-9]+([-\+][^\s]+)?\s*$")
        if not version.Success then failwith "No release version found in RELEASE_NOTES.md."
        version.Groups[1].Value, version.Groups[2].Value, version.Groups[3].Value

    let patchNumber buildNumber offset =
        let number = unsigned "BUILD_BUILDID" buildNumber
        if number = 0u then failwith "BUILD_BUILDID must be positive."
        let patch = uint64 number + uint64 (unsigned "PACKAGE_PATCH_OFFSET" offset)
        // Assembly and file version components stop at 65534.
        if patch > 65534UL then failwith "Package patch version exceeds the 65534 assembly version limit."
        patch

    /// CI package version: RELEASE_NOTES major.minor, patch from the build, heading suffix kept.
    let packageVersion notes buildNumber offset =
        let major, minor, suffix = releaseHeading notes
        sprintf "%s.%s.%d%s" major minor (patchNumber buildNumber offset) suffix

    /// Preview and promotion version: the same, but only from a numeric X.Y.Z heading.
    let releaseVersion notes buildNumber offset =
        match releaseHeading notes with
        | _, _, "" -> packageVersion notes buildNumber offset
        | _ -> failwith "Preview and promotion require a numeric X.Y.Z heading in RELEASE_NOTES.md."

    let previewOf (version: string) = version + PreviewSuffix

    let stripPreview (previewVersion: string) =
        if isNull previewVersion
           || not (Regex.IsMatch(previewVersion, @"^[0-9]+\.[0-9]+\.[0-9]+-preview\z")) then
            invalidOp "Expected an X.Y.N-preview package version."
        previewVersion.Substring(0, previewVersion.Length - PreviewSuffix.Length)

    let namespaceFqdn (value: string) =
        if not (Regex.IsMatch(value, @"^[a-zA-Z0-9][a-zA-Z0-9-]*\.servicebus\.windows\.net$")) then
            failwith "SERVICE_BUS_NAMESPACE must be an existing public Azure Service Bus namespace FQDN."
        value

    let metadata (version: string) (note: string) =
        let repository = "https://github.com/Azure/DatatypeChannels.ASB"
        let properties =
            [ "Copyright", "(c) Microsoft Corporation. All rights reserved."
              "Authors", "Eugene Tolmachev"
              "PackageProjectUrl", "https://Azure.github.io/DatatypeChannels.ASB"
              "RepositoryUrl", repository
              "PackageLicense", "MIT"
              "PackageReleaseNotes", note
              "PackageIconUrl", gitContent + "/master/docs/content/logo.png"
              "PackageTags", "Azure Service Bus;Datatype Channel;fsharp"
              "Version", version ]
        let elements = properties |> List.map (fun (name, value) -> XElement(XName.Get name, value))
        XElement(XName.Get "Project", XElement(XName.Get "PropertyGroup", elements)).ToString()

    let run (directory: string) (program: string) (arguments: string list) =
        let start = ProcessStartInfo(program, WorkingDirectory = directory, UseShellExecute = false)
        arguments |> List.iter start.ArgumentList.Add
        // Keep subprocess diagnostics to tool/exit code; never echo credentials or arguments.
        use child =
            try Process.Start start
            with :? System.ComponentModel.Win32Exception as error
                    when error.NativeErrorCode = 2 || error.NativeErrorCode = 3 ->
                failwithf "Required preinstalled tool '%s' is unavailable." program
        child.WaitForExit()
        if child.ExitCode <> 0 then failwithf "%s failed with exit code %d." program child.ExitCode

    let dotnet directory arguments = run directory "dotnet" arguments
    let solution = Path.Combine(root, "DatatypeChannels.ASB.sln")
    let libraryProject = Path.Combine(root, "src/DatatypeChannels.ASB/DatatypeChannels.ASB.fsproj")
    let artifactDirectory () = required "ARTIFACT_DIRECTORY" |> Path.GetFullPath
    let nugetConfig = Path.Combine(root, "NuGet.config")

    let readNotes () = File.ReadAllText(Path.Combine(root, "RELEASE_NOTES.md"))

    let currentVersion () =
        packageVersion (readNotes ()) (required "BUILD_BUILDID") (required "PACKAGE_PATCH_OFFSET")

    let currentReleaseVersion () =
        releaseVersion (readNotes ()) (required "BUILD_BUILDID") (required "PACKAGE_PATCH_OFFSET")

    let currentPreviewVersion () = previewOf (currentReleaseVersion ())

    [<RequireQualifiedAccess>]
    module Signing =
        let assertWindows () =
            if not (OperatingSystem.IsWindows()) then
                invalidOp "OneBranch signing verification requires the approved Windows image."

        let verifyBinary (path: string) =
            if not (OperatingSystem.IsWindows()) then
                invalidOp "Authenticode verification requires the approved Windows image."
            // An inherited PSModulePath may resolve PowerShell 7 modules that Windows PowerShell cannot load.
            // OneBranch silently signs with internal_azure_service (AME signer) if a profile is misspelled.
            let command =
                sprintf """
$ErrorActionPreference = 'Stop'
Import-Module -Name (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security')
$signature = Get-AuthenticodeSignature -LiteralPath '%s'
if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
    $null -eq $signature.SignerCertificate -or $null -eq $signature.TimeStamperCertificate) {
    throw 'Expected a valid, timestamped embedded Authenticode signature.'
}
if (-not $signature.SignerCertificate.Subject.StartsWith('CN=Microsoft Corporation,', [System.StringComparison]::Ordinal)) {
    throw 'Expected the external_distribution Microsoft Corporation signer.'
}
                    """ (path.Replace("'", "''"))
            run root "powershell" [ "-NoProfile"; "-NonInteractive"; "-Command"; command ]

        let verifyPackage path =
            // Presence is only an early rejection. NuGet must verify the actual signature.
            use archive = ZipFile.OpenRead path
            if isNull (archive.GetEntry SignatureEntry) then
                invalidOp "Expected a signed NuGet package; .signature.p7s is missing."
            dotnet root [ "nuget"; "verify"; "--all"; path ]

    let signingDirectory (artifact: string) = Path.TrimEndingDirectorySeparator artifact + ".signing"

    // Sibling of the artifact so OneBranch never uploads or scans the unsigned preview package.
    let previewDirectory (artifact: string) = Path.TrimEndingDirectorySeparator artifact + ".preview"

    let assertAssemblyVersion (expected: string) (path: string) =
        // ProductVersion carries SourceLink "+commit" metadata; the version itself must match exactly.
        let product = FileVersionInfo.GetVersionInfo(path).ProductVersion
        if String.IsNullOrEmpty product || product.Split('+')[0] <> expected then
            invalidOp "First-party binary version does not match the expected version."

    let writeMetadata () =
        let notes = File.ReadAllLines(Path.Combine(root, "RELEASE_NOTES.md"))
        let note = notes |> Array.find (fun line -> line.StartsWith("* ")) |> fun line -> line.Substring 2
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), metadata (currentVersion ()) note)

    let stageTestBinaries artifact =
        let relative = "tests/DatatypeChannels.ASB.Tests/bin/Release/net10.0/publish"
        let source = Path.Combine(root, relative)
        let destination = Path.Combine(artifact, "tests")
        if Directory.Exists destination then
            invalidOp "Test staging directory must not already exist."
        // VSTest loads the DLL; the unused apphost (.exe on Windows, extensionless on Unix) is not part of this artifact.
        let appHosts = set [ "DatatypeChannels.ASB.Tests.exe"; "DatatypeChannels.ASB.Tests" ]
        for file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories) do
            let relative = Path.GetRelativePath(source, file)
            if not (appHosts.Contains relative) then
                let target = Path.Combine(destination, relative)
                Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
                File.Copy(file, target, false)

    let inspect (path: string) (action: ZipArchive -> 'T) : 'T =
        use archive = ZipFile.OpenRead path
        action archive

    let entryBytes (entry: ZipArchiveEntry) =
        use stream = entry.Open()
        use buffer = new MemoryStream()
        stream.CopyTo buffer
        buffer.ToArray()

    let assertUniqueEntries (archive: ZipArchive) =
        // ZIP permits repeated names, and readers disagree on which copy wins.
        let names = archive.Entries |> Seq.map (fun entry -> entry.FullName.ToUpperInvariant())
        if Seq.length (Seq.distinct names) <> archive.Entries.Count then
            invalidOp "Archive contains duplicate entry names."

    let assertUnsigned (archive: ZipArchive) =
        if not (isNull (archive.GetEntry SignatureEntry)) then
            invalidOp "Preview packages must be unsigned; promotion signs them."

    let packageIdentity path =
        inspect path (fun archive ->
            assertUniqueEntries archive
            let entry = archive.GetEntry NuspecEntry
            if isNull entry then invalidOp "Package has no DatatypeChannels.ASB.nuspec."
            use stream = entry.Open()
            let document = XDocument.Load stream
            let value name =
                match document.Descendants() |> Seq.filter (fun node -> node.Name.LocalName = name) |> Seq.toList with
                | [ node ] -> node.Value
                | _ -> invalidOp (sprintf "Package manifest must contain exactly one %s." name)
            value "id", value "version")

    let packageFile (directory: string) version =
        let expected = Path.Combine(directory, $"DatatypeChannels.ASB.{version}.nupkg")
        if Directory.GetFiles(directory, "*.nupkg") <> [|expected|] then
            failwith "Expected exactly the package produced by this run."
        if packageIdentity expected <> (PackageId, version) then
            failwith "Package identity does not match this run."
        expected

    let hashBytes (content: byte[]) = SHA256.HashData content |> Convert.ToHexString

    let packageHash path =
        use stream = File.OpenRead path
        SHA256.HashData stream |> Convert.ToHexString

    let assertPackagedLibrary testLibrary package =
        let packagedHash = inspect package (fun archive -> archive.GetEntry LibraryEntry |> entryBytes |> hashBytes)
        if packagedHash <> packageHash testLibrary then
            failwith "The package library differs from the integration test library."

    let assertTestLibrary artifact package =
        assertPackagedLibrary (Path.Combine(artifact, "tests", LibraryName)) package

    let sealedPackage version artifact =
        let package = packageFile (Path.Combine(artifact, "nuget")) version
        let expectedHash = File.ReadAllText(Path.Combine(artifact, "package.sha256")).Trim()
        if packageHash package <> expectedHash then failwith "Package hash differs from the build artifact."
        package

    /// The unsigned preview drop: sealed X.Y.N-preview package whose DLL is the tested X.Y.N DLL.
    let verifyPreviewArtifact version artifact =
        let package = sealedPackage (previewOf version) artifact
        inspect package assertUnsigned
        assertTestLibrary artifact package
        assertAssemblyVersion version (Path.Combine(artifact, "tests", LibraryName))
        package

    let stageReleaseTools artifact =
        // OneBranch release jobs have no checkout. Use this exact entrypoint, not a second runner.
        for relativePath in ["build.fsx"; "global.json"; "NuGet.config"; "RELEASE_NOTES.md"] do
            File.Copy(Path.Combine(root, relativePath), Path.Combine(artifact, relativePath), true)

    /// Shared by ci-stage and preview-stage; version is the expected package version.
    let stageArtifact version artifact =
        let package = packageFile (Path.Combine(artifact, "nuget")) version
        stageTestBinaries artifact
        assertTestLibrary artifact package
        File.WriteAllText(Path.Combine(artifact, "package.sha256"), packageHash package)
        stageReleaseTools artifact

    let packLibrary (properties: string list) artifact =
        let packages = Path.Combine(artifact, "nuget")
        dotnet root
            ([ "pack"; libraryProject; "-c"; "Release"; "--no-build"; "--no-restore"; "--output"; packages ]
             @ properties)

    let assertTrusted () =
        if not (canTest (required "BUILD_REPOSITORY_NAME") (required "BUILD_REASON")
                    (required "BUILD_SOURCEBRANCH")) then
            failwith "Preview integration and publication require a trusted master run."
        // Require code already reviewed on master before Azure login.
        run root "git" ["merge-base"; "--is-ancestor"; "HEAD"; "origin/master"]

    let assertPromotion () =
        if not (canPromote (required "BUILD_REPOSITORY_NAME") (required "BUILD_REASON")
                    (required "BUILD_SOURCEBRANCH")) then
            invalidOp "Promotion requires a trusted manual master run."

    let assertRelease () =
        if not (canRelease (required "BUILD_REPOSITORY_NAME") (required "BUILD_REASON")
                    (required "BUILD_SOURCEBRANCH") (required "RELEASE_REQUESTED")) then
            failwith "Publishing requires explicit opt-in on a manual master run."

    let assertResults (directory: string) =
        let files = Directory.GetFiles(directory, "*.trx")
        if files.Length = 0 then failwith "Integration produced no TRX results."
        for file in files do
            let results = XDocument.Load file
            let counters = results.Descendants() |> Seq.find (fun node -> node.Name.LocalName = "Counters")
            let count name = counters.Attribute(XName.Get name).Value |> Int32.Parse
            let total = count "total"
            if total <= 0 || count "executed" <> total || count "failed" <> 0 || count "passed" <> total then
                failwith "Integration must execute and pass every test."

    let runIntegration artifact =
        let directory = Path.Combine(artifact, "tests")
        let settings = Path.Combine(directory, "local.settings.json")
        let results = Path.Combine(artifact, "results")
        let serviceBus = required "SERVICE_BUS_NAMESPACE" |> namespaceFqdn
        if File.Exists settings then failwith "Refusing to overwrite existing integration settings."
        // Do not accept stale results from an earlier attempt.
        if Directory.Exists results then Directory.Delete(results, true)
        File.WriteAllText(settings, JsonSerializer.Serialize {| ServiceBus = serviceBus |})
        try
            dotnet directory ["vstest"; "DatatypeChannels.ASB.Tests.dll"; "--logger:trx"; $"--ResultsDirectory:{results}"]
            assertResults results
        finally
            File.Delete settings

    let testPreview version artifact =
        verifyPreviewArtifact version artifact |> ignore
        runIntegration artifact

    let previewFeed (value: string) =
        let pattern = @"^https://pkgs\.dev\.azure\.com/avs-oss/([A-Za-z0-9._-]+/)?_packaging/[A-Za-z0-9._-]+/nuget/v3/index\.json\z"
        if isNull value || not (Regex.IsMatch(value, pattern)) then
            invalidOp "PREVIEW_FEED must be an avs-oss Azure Artifacts NuGet v3 feed URL."
        value

    let feedConfig (feed: string) (token: string) =
        let add (key: string) (value: string) =
            XElement(XName.Get "add", XAttribute(XName.Get "key", key), XAttribute(XName.Get "value", value))
        let sources = XElement(XName.Get "packageSources", XElement(XName.Get "clear"), add "preview" feed)
        let credentials =
            XElement(XName.Get "packageSourceCredentials",
                XElement(XName.Get "preview", add "Username" "avs-oss", add "ClearTextPassword" token))
        XElement(XName.Get "configuration", sources, credentials).ToString()

    /// The token exists only in a private temp config for the action, never in the repo or arguments.
    let withFeedConfig (feed: string) (token: string) (action: string -> unit) =
        let directory = Directory.CreateTempSubdirectory("dtc-feed-").FullName
        try
            let config = Path.Combine(directory, "NuGet.config")
            File.WriteAllText(config, feedConfig feed token)
            action config
        finally
            Directory.Delete(directory, true)

    let publishPreview version artifact =
        let feed = previewFeed (required "PREVIEW_FEED")
        let token = required "PREVIEW_FEED_TOKEN"
        let package = verifyPreviewArtifact version artifact
        assertResults (Path.Combine(artifact, "results"))
        withFeedConfig feed token (fun config ->
            // Azure Artifacts ignores the API key value but NuGet requires one; credentials come from config.
            dotnet root [ "nuget"; "push"; package; "--source"; "preview"; "--api-key"; "az"; "--configfile"; config ])

    /// Provenance written by promote-fetch; every later promotion and release step reads it.
    type Promotion =
        { PreviewRunId: uint32
          SourceVersion: string
          PreviewVersion: string
          PreviewSha256: string
          Version: string }

    let jsonOptions = JsonSerializerOptions(JsonSerializerDefaults.Web, WriteIndented = true)
    let promotionFile artifact = Path.Combine(artifact, "promotion.json")

    let writePromotion artifact (promotion: Promotion) =
        File.WriteAllText(promotionFile artifact, JsonSerializer.Serialize(promotion, jsonOptions))

    let readPromotion artifact =
        let promotion = JsonSerializer.Deserialize<Promotion>(File.ReadAllText(promotionFile artifact), jsonOptions)
        if stripPreview promotion.PreviewVersion <> promotion.Version then
            invalidOp "promotion.json versions are inconsistent."
        promotion

    /// The value at a property path; None when any segment is missing or not an object.
    let tryJsonProperty (path: string list) (element: JsonElement) =
        let child (node: JsonElement option) (name: string) =
            match node with
            | Some value when value.ValueKind = JsonValueKind.Object ->
                match value.TryGetProperty name with
                | true, found -> Some found
                | _ -> None
            | _ -> None
        path |> List.fold child (Some element)

    let tryJsonText (path: string list) (element: JsonElement) =
        match tryJsonProperty path element with
        | Some value when value.ValueKind = JsonValueKind.String -> Some (value.GetString())
        | _ -> None

    let tryJsonUInt32 (path: string list) (element: JsonElement) =
        match tryJsonProperty path element with
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetUInt32() with
            | true, number -> Some number
            | _ -> None
        | _ -> None

    let jsonPath (path: string list) = String.concat "." path

    /// Required text; a missing field names its path rather than raising KeyNotFoundException.
    let jsonText (path: string list) (element: JsonElement) =
        match tryJsonText path element with
        | Some text -> text
        | None -> invalidOp (sprintf "Azure DevOps response has no %s." (jsonPath path))

    let sameText (expected: string) (actual: string) =
        String.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)

    /// None when the text at path is present and accepted; otherwise the reason to reject.
    let fieldFailure (label: string) (path: string list) (accepted: string -> bool) (root: JsonElement) =
        match tryJsonText path root with
        | None -> Some (jsonPath path + " missing")
        | Some value when accepted value -> None
        | Some _ -> Some label

    let runIdFailure (runId: uint32) (root: JsonElement) =
        match tryJsonUInt32 [ "id" ] root with
        | None -> Some "id missing"
        | Some found when found = runId -> None
        | Some _ -> Some "run id"

    let isPreviewReason (reason: string) =
        [ "IndividualCI"; "BatchedCI"; "Manual" ] |> List.exists (fun trusted -> sameText trusted reason)

    /// Validates an Azure DevOps build record of the trusted preview definition; returns its commit.
    // GitHub-hosted runs identify the repository by repository.id (owner/name); there is no name.
    let previewRunCommit (runId: uint32) (json: string) =
        use document = JsonDocument.Parse json
        let root = document.RootElement
        let failures =
            [ runIdFailure runId root
              fieldFailure "status" [ "status" ] (sameText "completed") root
              fieldFailure "result" [ "result" ] (sameText "succeeded") root
              fieldFailure "definition" [ "definition"; "name" ] (fun name -> name = PreviewDefinition) root
              fieldFailure "repository" [ "repository"; "id" ] (fun repository -> repository = Repository) root
              fieldFailure "repository type" [ "repository"; "type" ] (sameText "GitHub") root
              fieldFailure "branch" [ "sourceBranch" ] (fun branch -> branch = Master) root
              fieldFailure "reason" [ "reason" ] isPreviewReason root ]
            |> List.choose id
        if not failures.IsEmpty then
            invalidOp (sprintf "Preview run %d cannot be promoted (%s)." runId (String.concat ", " failures))
        match tryJsonText [ "sourceVersion" ] root with
        | Some commit when Regex.IsMatch(commit, @"^[0-9a-f]{40}\z") -> commit
        | _ -> invalidOp "Preview run has no source commit."

    // Names in .pipelines/azure-pipelines-preview.yml; the check suite pins them to the YAML.
    let [<Literal>] BuildStage = "build"
    let [<Literal>] IntegrationStage = "integration"
    let [<Literal>] IntegrationJob = "integration"
    let [<Literal>] IntegrationTask = "Test the preview drop against the existing Service Bus namespace"
    let [<Literal>] PublishTask = "Publish the tested preview to the preview feed"
    // Azure DevOps identifies a job record as <stage>.<job>.__default.
    let integrationJobIdentifier = $"{IntegrationStage}.{IntegrationJob}.__default"

    /// The fields of an Azure DevOps build timeline record that promotion checks.
    type TimelineRecord =
        { RecordId: string
          ParentId: string option
          RecordType: string
          Identifier: string option
          Name: string option
          State: string option
          Result: string option }

    let timelineRecord (element: JsonElement) =
        { RecordId = jsonText [ "id" ] element
          ParentId = tryJsonText [ "parentId" ] element
          RecordType = jsonText [ "type" ] element
          Identifier = tryJsonText [ "identifier" ] element
          Name = tryJsonText [ "name" ] element
          State = tryJsonText [ "state" ] element
          Result = tryJsonText [ "result" ] element }

    let timelineRecords (json: string) =
        use document = JsonDocument.Parse json
        match tryJsonProperty [ "records" ] document.RootElement with
        | Some records when records.ValueKind = JsonValueKind.Array ->
            [ for record in records.EnumerateArray() -> timelineRecord record ]
        | _ -> invalidOp "Azure DevOps timeline has no records."

    let hasText (comparison: StringComparison) (expected: string) (value: string option) =
        value |> Option.exists (fun text -> String.Equals(expected, text, comparison))

    let succeededRecord (record: TimelineRecord) =
        hasText StringComparison.OrdinalIgnoreCase "completed" record.State
        && hasText StringComparison.OrdinalIgnoreCase "succeeded" record.Result

    /// Why the records found for one required step do not prove it ran and succeeded.
    let stepFailure (label: string) (found: TimelineRecord list) =
        match found with
        | [ record ] when succeededRecord record -> None
        | [ record ] ->
            Some (sprintf "%s %s/%s" label (defaultArg record.State "no state") (defaultArg record.Result "no result"))
        | [] -> Some (label + " missing")
        | _ -> Some (label + " ambiguous")

    let recordsOf (recordType: string) (records: TimelineRecord list) =
        records |> List.filter (fun record -> sameText recordType record.RecordType)

    let identified (identifier: string) (records: TimelineRecord list) =
        records |> List.filter (fun record -> hasText StringComparison.OrdinalIgnoreCase identifier record.Identifier)

    let taskFailure (job: TimelineRecord list) (name: string) (tasks: TimelineRecord list) =
        let found = tasks |> List.filter (fun task -> hasText StringComparison.Ordinal name task.Name)
        match stepFailure $"task '{name}'" found, job, found with
        | Some failure, _, _ -> Some failure
        | None, [ parent ], [ task ] when task.ParentId = Some parent.RecordId -> None
        | None, _, _ -> Some $"task '{name}' outside job {integrationJobIdentifier}"

    /// Why a timeline does not prove the build, integration and publication steps all succeeded.
    let timelineFailures (records: TimelineRecord list) =
        let stages = recordsOf "Stage" records
        let job = recordsOf "Job" records |> identified integrationJobIdentifier
        let tasks = recordsOf "Task" records
        [ stepFailure $"stage {BuildStage}" (identified BuildStage stages)
          stepFailure $"stage {IntegrationStage}" (identified IntegrationStage stages)
          stepFailure $"job {integrationJobIdentifier}" job
          taskFailure job IntegrationTask tasks
          taskFailure job PublishTask tasks ]
        |> List.choose id

    /// A manual run can deselect integration and still succeed with a build-stage drop; reject that.
    let assertPreviewTimeline (runId: uint32) (json: string) =
        match timelineFailures (timelineRecords json) with
        | [] -> ()
        | failures ->
            invalidOp (sprintf "Preview run %d was not integration-tested and published (%s)."
                           runId (String.concat ", " failures))

    let dropUrl (json: string) =
        use document = JsonDocument.Parse json
        let root = document.RootElement
        if jsonText [ "name" ] root <> "drop" then invalidOp "Preview run artifact is not the drop."
        match Uri.TryCreate(jsonText [ "resource"; "downloadUrl" ] root, UriKind.Absolute) with
        | true, uri when uri.Scheme = Uri.UriSchemeHttps && uri.IsDefaultPort
                         && (uri.Host = "dev.azure.com" || uri.Host.EndsWith(".artifacts.visualstudio.com")) -> uri
        | _ -> invalidOp "Preview drop download URL is not an Azure DevOps HTTPS URL."

    let dropPath (target: string) (relative: string) =
        let segments = relative.Split([| '/'; '\\' |])
        let path = Path.GetFullPath(Path.Combine(target, relative))
        if Path.IsPathRooted relative || relative.Contains ':' || Array.contains ".." segments
           || not (path.StartsWith(target + string Path.DirectorySeparatorChar, StringComparison.Ordinal)) then
            invalidOp "Preview drop contains an unsafe path."
        path

    let extractDrop (destination: string) (zip: Stream) =
        use archive = new ZipArchive(zip, ZipArchiveMode.Read)
        assertUniqueEntries archive
        // Azure DevOps wraps a downloaded artifact in a folder named after it.
        let wrapped (entry: ZipArchiveEntry) = entry.FullName.StartsWith("drop/", StringComparison.Ordinal)
        let prefix = if Seq.forall wrapped archive.Entries then "drop/" else ""
        let target = Path.GetFullPath destination
        for entry in archive.Entries |> Seq.filter (fun entry -> entry.FullName <> prefix) do
            let path = dropPath target (entry.FullName.Substring prefix.Length)
            if entry.FullName.EndsWith "/" then Directory.CreateDirectory path |> ignore
            else
                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                entry.ExtractToFile(path, false)

    let readAll (get: Uri -> Stream) (uri: Uri) =
        use stream = get uri
        use reader = new StreamReader(stream)
        reader.ReadToEnd()

    let download (get: Uri -> Stream) (uri: Uri) (path: string) =
        use source = get uri
        use target = new FileStream(path, FileMode.CreateNew)
        source.CopyTo target

    let extractDropFile (destination: string) (zip: string) =
        use stream = File.OpenRead zip
        extractDrop destination stream

    /// Validates the preview run and its timeline before downloading anything, then extracts its drop.
    let fetchDrop (get: Uri -> Stream) (runId: uint32) (work: string) =
        let commit = previewRunCommit runId (readAll get (Uri $"{previewBuilds}/{runId}?api-version=7.1"))
        assertPreviewTimeline runId (readAll get (Uri $"{previewBuilds}/{runId}/timeline?api-version=7.1"))
        let url = dropUrl (readAll get (Uri $"{previewBuilds}/{runId}/artifacts?artifactName=drop&api-version=7.1"))
        let zip = Path.Combine(work, "drop.zip")
        download get url zip
        let drop = Path.Combine(work, "drop")
        extractDropFile drop zip
        commit, drop

    /// The single sealed, unsigned X.Y.N-preview package of a preview drop: path and version.
    let previewPackage (drop: string) =
        let path =
            match Directory.GetFiles(Path.Combine(drop, "nuget"), "*.nupkg") with
            | [| path |] -> path
            | _ -> invalidOp "Preview drop must contain exactly one package."
        let id, previewVersion = packageIdentity path
        stripPreview previewVersion |> ignore
        if id <> PackageId || Path.GetFileName path <> $"{PackageId}.{previewVersion}.nupkg" then
            invalidOp "Preview package identity does not match DatatypeChannels.ASB."
        if packageHash path <> File.ReadAllText(Path.Combine(drop, "package.sha256")).Trim() then
            invalidOp "Preview package hash differs from its drop."
        inspect path assertUnsigned
        path, previewVersion

    let extractLibrary (package: string) (destination: string) =
        inspect package (fun archive ->
            match archive.GetEntry LibraryEntry with
            | null -> invalidOp "Package has no lib/net10.0 first-party library."
            | entry -> entry.ExtractToFile(destination, false))

    let createdDirectory (path: string) = (Directory.CreateDirectory path).FullName

    /// promote-fetch: preview copy, DLL to sign and provenance; HTTP is injected through get.
    let fetchPreview (get: Uri -> Stream) (runId: uint32) (artifact: string) =
        let work = Directory.CreateTempSubdirectory("dtc-preview-").FullName
        try
            let commit, drop = fetchDrop get runId work
            let package, previewVersion = previewPackage drop
            let version = stripPreview previewVersion
            let library = Path.Combine(createdDirectory (signingDirectory artifact), LibraryName)
            extractLibrary package library
            assertAssemblyVersion version library
            let copy = Path.Combine(createdDirectory (previewDirectory artifact), Path.GetFileName package)
            File.Copy(package, copy, false)
            let promotion =
                { PreviewRunId = runId; SourceVersion = commit; PreviewVersion = previewVersion
                  PreviewSha256 = packageHash copy; Version = version }
            writePromotion (createdDirectory artifact) promotion
            promotion
        finally
            Directory.Delete(work, true)

    let azureDevOps (client: HttpClient) (token: string) (uri: Uri) : Stream =
        use request = new HttpRequestMessage(HttpMethod.Get, uri)
        request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token)
        let response = client.Send(request, HttpCompletionOption.ResponseHeadersRead)
        // A rejected token yields a 203 sign-in page, so require exactly 200.
        if response.StatusCode <> HttpStatusCode.OK then
            response.Dispose()
            invalidOp (sprintf "Azure DevOps returned HTTP %d for %s." (int response.StatusCode) uri.AbsolutePath)
        response.Content.ReadAsStream()

    let assertEmpty (paths: string list) =
        for path in paths do
            if Directory.Exists path && not (Seq.isEmpty (Directory.EnumerateFileSystemEntries path)) then
                invalidOp "Promotion requires empty artifact, signing and preview directories."

    /// The preview run to promote; 0 is the pipeline parameter's "not set" default.
    let previewRunId (value: string) =
        match unsigned "PREVIEW_RUN_ID" value with
        | 0u -> invalidOp "Set previewRunId to the avs-oss DatatypeChannels.ASB-Preview run to promote."
        | runId -> runId

    let promoteFetch artifact =
        assertPromotion ()
        Signing.assertWindows ()
        assertEmpty [ artifact; signingDirectory artifact; previewDirectory artifact ]
        let runId = required "PREVIEW_RUN_ID" |> previewRunId
        let token = required "AVS_OSS_TOKEN"
        use client = new HttpClient(Timeout = TimeSpan.FromMinutes 10.0)
        let promotion = fetchPreview (azureDevOps client token) runId artifact
        printfn "Fetched %s from preview run %d (%s); promoting as %s."
            promotion.PreviewVersion runId promotion.SourceVersion promotion.Version

    let versionElement (version: string) = $"<version>{version}</version>"

    // Latin-1 maps each byte to one char, so this ASCII edit leaves every other byte untouched.
    let replaceVersion (promotion: Promotion) (allowed: int list) (content: byte[]) =
        let text = Encoding.Latin1.GetString content
        let source = versionElement promotion.PreviewVersion
        if not (List.contains (text.Split(source).Length - 1) allowed) then
            invalidOp "Package metadata must carry the preview version exactly once."
        Encoding.Latin1.GetBytes(text.Replace(source, versionElement promotion.Version))

    let isCoreProperties (name: string) =
        name.StartsWith("package/services/metadata/core-properties/", StringComparison.Ordinal)
        && name.EndsWith(".psmdcp", StringComparison.Ordinal)

    let promotedContent (signedLibrary: byte[]) (promotion: Promotion) (name: string) (content: byte[]) =
        match name with
        | LibraryEntry -> signedLibrary
        | NuspecEntry -> replaceVersion promotion [ 1 ] content
        | _ when isCoreProperties name -> replaceVersion promotion [ 0; 1 ] content
        | _ -> content

    /// Copies the preview entry by entry in order; only the DLL and version metadata change.
    let repack (signedLibrary: byte[]) (promotion: Promotion) (source: Stream) (target: Stream) =
        use input = new ZipArchive(source, ZipArchiveMode.Read, true)
        assertUniqueEntries input
        assertUnsigned input
        for name in [ NuspecEntry; LibraryEntry ] do
            if isNull (input.GetEntry name) then invalidOp (sprintf "Preview package has no %s." name)
        use output = new ZipArchive(target, ZipArchiveMode.Create, true)
        for entry in input.Entries do
            let content = promotedContent signedLibrary promotion entry.FullName (entryBytes entry)
            let copy = output.CreateEntry entry.FullName
            copy.LastWriteTime <- entry.LastWriteTime
            use stream = copy.Open()
            stream.Write(content, 0, content.Length)

    let normalizedManifest (expected: string) (content: byte[]) =
        use stream = new MemoryStream(content)
        let document = XDocument.Load(stream, LoadOptions.PreserveWhitespace)
        let versions =
            document.Descendants() |> Seq.filter (fun node -> node.Name.LocalName = "version") |> Seq.toList
        if versions |> List.forall (fun node -> node.Value = expected) then
            versions |> List.iter (fun node -> node.Value <- "")
            Some document
        else None

    let sameManifest (promotion: Promotion) (before: byte[]) (after: byte[]) =
        match normalizedManifest promotion.PreviewVersion before, normalizedManifest promotion.Version after with
        | Some preview, Some promoted -> XNode.DeepEquals(preview, promoted)
        | _ -> false

    let promotedEntryMatches signedHash (promotion: Promotion) (name: string) (before: byte[]) (after: byte[]) =
        match name with
        | LibraryEntry -> hashBytes after = signedHash
        | NuspecEntry -> sameManifest promotion before after
        | _ when isCoreProperties name -> sameManifest promotion before after
        | _ -> before = after

    let entryNames (archive: ZipArchive) = archive.Entries |> Seq.map (fun entry -> entry.FullName) |> Set.ofSeq

    /// The promoted package equals the preview except for signatures, the signed DLL and the version.
    let assertPromoted (preview: string) (final: string) (signedHash: string) (promotion: Promotion) =
        inspect preview (fun before ->
            inspect final (fun after ->
                assertUniqueEntries before
                assertUniqueEntries after
                if entryNames before <> Set.remove SignatureEntry (entryNames after) then
                    invalidOp "Promoted package entries differ from the preview."
                for entry in before.Entries do
                    let promoted = entryBytes (after.GetEntry entry.FullName)
                    if not (promotedEntryMatches signedHash promotion entry.FullName (entryBytes entry) promoted) then
                        invalidOp (sprintf "Promoted entry %s differs from the preview." entry.FullName)))

    let signedLibrary artifact =
        let directory = signingDirectory artifact
        let library = Path.Combine(directory, LibraryName)
        if not (Directory.Exists directory)
           || Directory.GetFiles(directory, "*", SearchOption.AllDirectories) <> [| library |] then
            invalidOp "Signing input must contain exactly the fetched first-party DLL; run promote-fetch first."
        library

    let previewCopy artifact (promotion: Promotion) =
        let directory = previewDirectory artifact
        let expected = Path.Combine(directory, $"{PackageId}.{promotion.PreviewVersion}.nupkg")
        if not (Directory.Exists directory)
           || Directory.GetFiles(directory, "*", SearchOption.AllDirectories) <> [| expected |]
           || packageHash expected <> promotion.PreviewSha256 then
            invalidOp "The fetched preview package changed after promote-fetch."
        expected

    let verifyPackagedLibrary version package =
        let directory = Directory.CreateTempSubdirectory("dtc-library-").FullName
        try
            let library = Path.Combine(directory, LibraryName)
            extractLibrary package library
            assertAssemblyVersion version library
            Signing.verifyBinary library
        finally
            Directory.Delete(directory, true)

    let writePromoted signedBytes promotion (preview: string) (final: string) =
        use source = File.OpenRead preview
        use target = new FileStream(final, FileMode.CreateNew)
        repack signedBytes promotion source target

    let packPromotion artifact =
        assertPromotion ()
        let packages = Path.Combine(artifact, "nuget")
        if Directory.Exists packages then
            invalidOp "Refusing to repack an existing promoted package; start a fresh run."
        let library = signedLibrary artifact
        let promotion = readPromotion artifact
        assertAssemblyVersion promotion.Version library
        Signing.verifyBinary library
        let preview = previewCopy artifact promotion
        let final = Path.Combine(createdDirectory packages, $"{PackageId}.{promotion.Version}.nupkg")
        writePromoted (File.ReadAllBytes library) promotion preview final
        assertPromoted preview final (packageHash library) promotion

    let stagePromotion artifact =
        assertPromotion ()
        if File.Exists(Path.Combine(artifact, "package.sha256")) then
            invalidOp "Refusing to restage a sealed promoted artifact."
        let library = signedLibrary artifact
        let promotion = readPromotion artifact
        let package = packageFile (Path.Combine(artifact, "nuget")) promotion.Version
        Signing.verifyPackage package
        assertPromoted (previewCopy artifact promotion) package (packageHash library) promotion
        verifyPackagedLibrary promotion.Version package
        File.WriteAllText(Path.Combine(artifact, "package.sha256"), packageHash package)
        stageReleaseTools artifact

    let preparePublication artifact =
        assertRelease ()
        // This job's BUILD_BUILDID belongs to the msazure run; the version comes from promotion.json.
        let promotion = readPromotion artifact
        let package = sealedPackage promotion.Version artifact
        Signing.verifyPackage package
        verifyPackagedLibrary promotion.Version package
        printfn "Validated %s (SHA256 %s)." (Path.GetFileName package) (packageHash package)
        printfn "Ready for the governed OneBranch push task. This target does not publish packages."

Target.description "Remove local build output (no Azure operations)."
Target.create "clean" (fun _ ->
    !! "**/bin"
    ++ "**/obj"
    ++ "out"
    |> Seq.iter Shell.cleanDir
)

Target.description "Restore local solution dependencies."
Target.create "restore" (fun _ ->
    DotNet.restore (fun options -> { options with ConfigFile = Some Pipeline.nugetConfig }) "."
)

Target.description "Build/publish local solution output without running integration tests."
Target.create "build" (fun _ ->
    let args = "--no-restore"
    DotNet.publish (fun a -> a.WithCommon (fun c -> { c with CustomParams = Some args})) "."
)

Target.description "Run local integration tests; requires settings and Azure identity (default)."
Target.create "test" (fun _ ->
    let args = "--no-restore"
    DotNet.test (fun a -> a.WithCommon (fun c -> { c with CustomParams = Some args})) "."
)

Target.description "Build local development packages and copy them to out."
Target.create "package" (fun _ ->
    let args = sprintf "/p:Version=%s --no-restore" ver.Value.AsString
    DotNet.pack (fun a -> a.WithCommon (fun c -> { c with CustomParams = Some args })) "."
    !! "src/DatatypeChannels.ASB/bin/Release/*.nupkg"
    |> Shell.copyFiles "out"
)

Target.description "Generate local package and documentation metadata."
Target.create "meta" (fun _ ->
    [ "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">"
      "<PropertyGroup>"
      "<Copyright>(c) Microsoft Corporation. All rights reserved.</Copyright>"
      "<Authors>Eugene Tolmachev</Authors>"
      sprintf "<PackageProjectUrl>%s</PackageProjectUrl>" gitIO
      sprintf "<RepositoryUrl>%s/%s</RepositoryUrl>" gitHome gitName
      "<PackageLicense>MIT</PackageLicense>"
      sprintf "<PackageReleaseNotes>%s</PackageReleaseNotes>" (List.head release.Value.Notes)
      sprintf "<PackageIconUrl>%s/master/docs/content/logo.png</PackageIconUrl>" gitContent
      "<PackageTags>Azure Service Bus;Datatype Channel;fsharp</PackageTags>"
      sprintf "<Version>%s</Version>" (string ver.Value)
      sprintf "<FsDocsLogoSource>%s/master/docs/img/logo.png</FsDocsLogoSource>" gitContent
      sprintf "<FsDocsLicenseLink>%s/%s/blob/master/LICENSE</FsDocsLicenseLink>" gitHome gitName
      sprintf "<FsDocsReleaseNotesLink>%s/%s/blob/master/RELEASE_NOTES.md</FsDocsReleaseNotesLink>" gitHome gitName
      "<FsDocsNavbarPosition>fixed-right</FsDocsNavbarPosition>"
      "<FsDocsWarnOnMissingDocs>true</FsDocsWarnOnMissingDocs>"
      "<FsDocsTheme>default</FsDocsTheme>"
      "</PropertyGroup>"
      "</Project>"]
    |> File.write false "Directory.Build.props"
)

Target.description "Generate documentation after local integration tests."
Target.create "generateDocs" (fun _ ->
   Shell.cleanDir ".fsdocs"
   DotNet.exec id "fsdocs" "build --clean" |> ignore
)

Target.description "Watch documentation using the preinstalled/restored fsdocs tool."
Target.create "watchDocs" (fun _ ->
   Shell.cleanDir ".fsdocs"
   DotNet.exec id "fsdocs" "watch" |> ignore
)

Target.description "Publish documentation to gh-pages; requires Git push permission."
Target.create "releaseDocs" (fun _ ->
    let tempDocsDir = "tmp/gh-pages"
    Shell.cleanDir tempDocsDir
    Git.Repository.cloneSingleBranch "" gitRepo "gh-pages" tempDocsDir
    Git.Repository.fullClean tempDocsDir
    Shell.copyRecursive "output" tempDocsDir true |> Trace.tracefn "%A"
    Git.Staging.stageAll tempDocsDir
    Git.Commit.exec tempDocsDir (sprintf "Update generated documentation for version %s" release.Value.NugetVersion)
    Git.Branches.push tempDocsDir
)

Target.description "Explicit local Azure provisioning: init <region> <resource-group> <namespace>."
Target.create "init" (fun p ->
    let loc, rg, privateName =
        match p.Context.Arguments with
        | [location; rg; name] -> Location location, rg, name
        | _ -> failwith "Init requires parameters: Azure region, resource group to deploy into and Service Bus namespace to create."
    let currentUser = Az.currentUserId()
    ARM.init (currentUser, "User") loc rg privateName
)

Target.description "Retired CI provisioning; always fails. Administrators supply the test namespace."
Target.create "initCI" (fun _ ->
    failwith "CI provisioning is retired. See docs/azure-pipelines.md.")

Target.description "Validate CI configuration and the preinstalled SDK before writing build output."
Target.create "ci-preflight" (fun _ ->
    Pipeline.artifactDirectory () |> ignore
    if not (System.IO.File.Exists Pipeline.nugetConfig) then failwith "NuGet.config is required."
    Pipeline.required "CHECK_DIRECTORY" |> ignore
    Pipeline.currentVersion () |> ignore
    Pipeline.dotnet root ["--version"]
)

Target.description "Run offline pipeline/target contracts; CHECK_DIRECTORY must be external scratch."
Target.create "check" (fun _ ->
    Pipeline.dotnet root
        ["fsi"; System.IO.Path.Combine(root, "tests/Pipeline.Tests.fsx"); Pipeline.required "CHECK_DIRECTORY"]
)

Target.description "Generate CI metadata using Build.BuildId plus PACKAGE_PATCH_OFFSET."
Target.create "ci-meta" (fun _ -> Pipeline.writeMetadata ())

Target.description "Restore the solution using the repository's internal-only NuGet.config."
Target.create "ci-restore" (fun _ ->
    Pipeline.dotnet root ["restore"; Pipeline.solution; "--configfile"; Pipeline.nugetConfig]
)

Target.description "Compile Release library and integration binaries without restoring."
Target.create "ci-build" (fun _ ->
    // Test-local Directory.Build.props shadows root metadata; version both first-party DLLs.
    let version = Pipeline.currentVersion ()
    Pipeline.dotnet root
        [ "publish"; Pipeline.solution; "-c"; "Release"; "--no-restore"; $"-p:Version={version}" ]
)

Target.description "Pack the compiled library as X.Y.N without building or restoring."
Target.create "ci-package" (fun _ -> Pipeline.packLibrary [] (Pipeline.artifactDirectory ()))

Target.description "Stage the X.Y.N package, matching test binaries, hash and this entrypoint into the drop."
Target.create "ci-stage" (fun _ ->
    Pipeline.stageArtifact (Pipeline.currentVersion ()) (Pipeline.artifactDirectory ()))

Target.description "Unsigned PR build/check/package graph without Azure or publication credentials."
Target.create "ci" ignore

Target.description "Require a numeric RELEASE_NOTES.md base for X.Y.N-preview before building."
Target.create "preview-preflight" (fun _ -> Pipeline.currentPreviewVersion () |> ignore)

Target.description "Pack the compiled X.Y.N assemblies as package version X.Y.N-preview; never builds."
Target.create "preview-package" (fun _ ->
    let packageVersion = Pipeline.currentPreviewVersion ()
    Pipeline.packLibrary [ $"-p:PackageVersion={packageVersion}" ] (Pipeline.artifactDirectory ())
)

Target.description "Stage the preview package, tested binaries, hash and this entrypoint; verify exact versions."
Target.create "preview-stage" (fun _ ->
    let artifact = Pipeline.artifactDirectory ()
    Pipeline.stageArtifact (Pipeline.currentPreviewVersion ()) artifact
    Pipeline.verifyPreviewArtifact (Pipeline.currentReleaseVersion ()) artifact |> ignore
)

Target.description "Trusted avs-oss preview build graph: build, check and package X.Y.N-preview; no credentials."
Target.create "preview" ignore

Target.description "Require trusted master and ancestry on master before Azure login."
Target.create "check-trust" (fun _ -> Pipeline.assertTrusted ())

Target.description "Verify the unsigned preview drop, then test it against existing Service Bus (Azure login)."
Target.create "preview-integration" (fun _ ->
    // FAKE supports --single-target; the privileged boundary must still fail closed.
    Pipeline.assertTrusted ()
    Pipeline.testPreview (Pipeline.currentReleaseVersion ()) (Pipeline.artifactDirectory ())
)

Target.description "Push the tested preview drop to PREVIEW_FEED through a temporary credential config."
Target.create "preview-publish" (fun _ ->
    Pipeline.assertTrusted ()
    Pipeline.publishPreview (Pipeline.currentReleaseVersion ()) (Pipeline.artifactDirectory ())
)

Target.description "Verify one avs-oss preview run, fetch its tested package and isolate the DLL for signing."
Target.create "promote-fetch" (fun _ -> Pipeline.promoteFetch (Pipeline.artifactDirectory ()))

Target.description "Resume after DLL signing: verify it and repack the preview as X.Y.N; never builds."
Target.create "promote-pack" (fun _ -> Pipeline.packPromotion (Pipeline.artifactDirectory ()))

Target.description "Resume after NuGet signing: verify signatures against the preview, then seal the artifact."
Target.create "promote-stage" (fun _ -> Pipeline.stagePromotion (Pipeline.artifactDirectory ()))

Target.description "Require a manual protected master run with explicit release opt-in."
Target.create "publish-check" (fun _ -> Pipeline.assertRelease ())

Target.description "Validate the promoted, signed package for the governed OneBranch push task; never pushes."
Target.create "publish" (fun _ -> Pipeline.preparePublication (Pipeline.artifactDirectory ()))

Target.description "Release preparation alias for the artifact-only publish graph (never builds or pushes)."
Target.create "release" ignore

Target.description "Show FAKE dependency graphs without running target bodies: graph [target ...]."
Target.create "graph" (fun parameters ->
    match parameters.Context.Arguments with
    | [] ->
        Target.listAvailable ()
        printfn "Usage: dotnet fsi build.fsx -t graph <target> [<target> ...]"
    | targets -> targets |> List.iter (Target.printDependencyGraph true)
)

"clean"
  ==> "restore"
  ==> "meta"
  ==> "build"
  ==> "test"
  ==> "generateDocs"

"build"
  ==> "package"

"releaseDocs"
  <== ["test"; "generateDocs" ]

// Trust domains are separate graphs, not conditionals inside a second runner.
"ci-meta" <== ["ci-preflight"; "check"]

"ci-meta"
  ==> "ci-restore"
  ==> "ci-build"
  ==> "ci-package"
  ==> "ci-stage"
  ==> "ci"

// Preview shares the build but never ci-package/ci-stage. Soft ordering fails a suffixed
// heading before the slow check/build without adding preview-preflight to the PR closure.
"preview-preflight" ?=> "ci-preflight" |> ignore
"preview-preflight" ?=> "check" |> ignore
"preview-package" <== [ "preview-preflight"; "ci-build" ]

"preview-package"
  ==> "preview-stage"
  ==> "preview"

"check-trust" ==> "preview-integration"
"check-trust" ==> "preview-publish"

// Promotion steps are separated by OneBranch signing tasks; each closure stands alone.
// Never attach build/pack/clean or live integration to the promotion or publication graphs.
"publish-check"
  ==> "publish"
  ==> "release"

if isEntryPoint then Target.runOrDefaultWithArguments "test"
