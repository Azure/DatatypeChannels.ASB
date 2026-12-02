#!/usr/bin/env -S dotnet fsi
#load "../build.fsx"

open System
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Text.Json
open System.Xml.Linq
open Build.Pipeline

let mutable count = 0
let check name condition =
    if not condition then failwithf "FAIL: %s" name
    count <- count + 1
    printfn "PASS: %s" name

let rejects name action =
    let rejected = try action (); false with _ -> true
    check name rejected

// The PR pipeline runs these checks on Linux; official builds run them on Windows.
let isWindows = OperatingSystem.IsWindows()

let configPath = Path.Combine(Build.root, "NuGet.config")
check "repository has explicit NuGet configuration" (File.Exists configPath)
let consumptionFeed =
    "https://pkgs.dev.azure.com/avs-oss/Public/_packaging/OSS-FSharp-Consumption/nuget/v3/index.json"
let config = XDocument.Load configPath
let sources = config.Root.Element(XName.Get "packageSources").Elements() |> Seq.toList
check "NuGet clears inherited package sources first"
    (sources.Head.Name.LocalName = "clear")
check "only the team consumption feed is configured"
    (sources.Length = 2 && sources[1].Name.LocalName = "add"
     && sources[1].Attribute(XName.Get "key").Value = "OSS-FSharp-Consumption"
     && sources[1].Attribute(XName.Get "value").Value = consumptionFeed)
check "NuGet does not inherit public audit sources"
    (config.Root.Element(XName.Get "auditSources").Elements()
     |> Seq.map (fun element -> element.Name.LocalName) |> Seq.toList = ["clear"])
check "NuGet configuration contains no credentials"
    (config.Root.Elements()
     |> Seq.forall (fun element -> List.contains element.Name.LocalName ["packageSources"; "auditSources"]))

let dotnetOutput directory (arguments: string list) =
    let start =
        ProcessStartInfo("dotnet", WorkingDirectory = directory, UseShellExecute = false,
                        RedirectStandardOutput = true, RedirectStandardError = true)
    arguments |> List.iter start.ArgumentList.Add
    use child = Process.Start start
    let output = child.StandardOutput.ReadToEndAsync()
    let errors = child.StandardError.ReadToEndAsync()
    if not (child.WaitForExit(60000)) then
        child.Kill(true)
        failwith "dotnet probe timed out."
    child.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult()

let effectiveSources directory =
    let code, output, _ = dotnetOutput directory ["nuget"; "list"; "source"; "--format"; "short"]
    check "NuGet source probe succeeded" (code = 0)
    output.Trim()

check "normal SDK commands use only the repository feed"
    (effectiveSources Build.root = $"E {consumptionFeed}")
check "FSI test script directory resolves only the repository feed"
    (effectiveSources (Path.Combine(Build.root, "tests")) = $"E {consumptionFeed}")

let repository = "Azure/DatatypeChannels.ASB"
for reason in ["IndividualCI"; "BatchedCI"; "Manual"] do
    check $"{reason} master integration" (canTest repository reason "refs/heads/master")
    check $"{reason} tag cannot integrate" (not (canTest repository reason "refs/tags/v3.1.1"))

for reason in ["PullRequest"; "Schedule"; "ResourceTrigger"; ""] do
    check $"{reason} cannot integrate" (not (canTest repository reason "refs/tags/v3.1.1"))

for branch in ["refs/heads/feature"; "refs/pull/42/merge"; "refs/tags"; "refs/tags/"; ""] do
    check $"untrusted ref {branch}" (not (canTest repository "Manual" branch))

check "fork cannot integrate" (not (canTest "someone/DatatypeChannels.ASB" "Manual" "refs/heads/master"))
check "manual opted-in master can release" (canRelease repository "Manual" "refs/heads/master" "true")
for reason in ["IndividualCI"; "BatchedCI"; "PullRequest"; "Schedule"] do
    check $"{reason} cannot release" (not (canRelease repository reason "refs/heads/master" "true"))
for requested in ["false"; ""; "$(RELEASE_REQUESTED)"] do
    check $"opt-in {requested} fails closed" (not (canRelease repository "Manual" "refs/heads/master" requested))
check "tag cannot release" (not (canRelease repository "Manual" "refs/tags/v3.1.1" "true"))
check "fork cannot release" (not (canRelease "fork/repo" "Manual" "refs/heads/master" "true"))

check "run-number version preserved" (packageVersion "### 3.1.0\n* note" "42" "0" = "3.1.42")
check "offset prevents cutover collisions" (packageVersion "### 3.1.0" "42" "1000" = "3.1.1042")
check "prerelease preserved" (packageVersion "### 1.0.0-beta-1" "7" "0" = "1.0.7-beta-1")
for number in [""; "0"; "-1"; "x"; "4294967296"] do
    rejects $"invalid build number {number}" (fun () -> packageVersion "### 3.1.0" number "0" |> ignore)
rejects "overflow" (fun () -> packageVersion "### 3.1.0" "4294967295" "1" |> ignore)
rejects "invalid notes" (fun () -> packageVersion "not a version" "1" "0" |> ignore)

check "namespace accepted" (namespaceFqdn "datatype-channels-ci.servicebus.windows.net" = "datatype-channels-ci.servicebus.windows.net")
for value in [""; "$(SERVICE_BUS_NAMESPACE)"; "Endpoint=sb://x"; "https://x.servicebus.windows.net"; "x.example.com"] do
    rejects $"invalid namespace {value}" (fun () -> namespaceFqdn value |> ignore)

let xml = XDocument.Parse(metadata "3.1.42" "A & B < C")
let property name = xml.Root.Element(XName.Get "PropertyGroup").Element(XName.Get name).Value
check "metadata version" (property "Version" = "3.1.42")
check "release notes XML escaped" (property "PackageReleaseNotes" = "A & B < C")
check "package author retained" (property "Authors" = "Eugene Tolmachev")
check "repository metadata retained" (property "RepositoryUrl" = "https://github.com/Azure/DatatypeChannels.ASB")

let fixtureRoot =
    match fsi.CommandLineArgs |> Array.skip 1 with
    | [| directory |] -> Path.Combine(Path.GetFullPath directory, Guid.NewGuid().ToString("N"))
    | _ -> failwith "Provide a scratch directory outside the repository for artifact/result fixtures."

let writePackage path id version =
    use archive = ZipFile.Open(path, ZipArchiveMode.Create)
    let writeEntry name content =
        use writer = new StreamWriter(archive.CreateEntry(name).Open())
        writer.Write(content: string)
    writeEntry "DatatypeChannels.ASB.nuspec"
        $"<package><metadata><id>{id}</id><version>{version}</version></metadata></package>"
    writeEntry "lib/net10.0/DatatypeChannels.ASB.dll" "fixture-library"

let writeResults path total executed passed failed =
    File.WriteAllText(path,
        $"<TestRun><ResultSummary><Counters total='{total}' executed='{executed}' passed='{passed}' failed='{failed}' /></ResultSummary></TestRun>")

Directory.CreateDirectory fixtureRoot |> ignore
try
    stageReleaseTools fixtureRoot
    for relativePath in
        ["build.fsx"; "global.json"; "NuGet.config"; "RELEASE_NOTES.md"] do
        let actual = File.ReadAllBytes(Path.Combine(fixtureRoot, relativePath))
        let expected = File.ReadAllBytes(Path.Combine(Build.root, relativePath))
        check $"release artifact includes exact {relativePath}" (actual = expected)
    check "checkout-free artifact resolves only the repository feed"
        (effectiveSources fixtureRoot = $"E {consumptionFeed}")
    let parent = Path.Combine(fixtureRoot, "source-parent")
    let child = Path.Combine(parent, "child")
    Directory.CreateDirectory child |> ignore
    File.WriteAllText(Path.Combine(parent, "NuGet.config"),
        "<configuration><packageSources><add key='inherited' value='https://inherited.example.invalid/v3/index.json' /></packageSources></configuration>")
    File.Copy(configPath, Path.Combine(child, "NuGet.config"))
    check "repository config clears an inherited source in real NuGet resolution"
        (effectiveSources child = $"E {consumptionFeed}")
    check "release artifact has no source checkout"
        (not (Directory.Exists(Path.Combine(fixtureRoot, ".git"))))
    // The real artifact-hosted release target must validate without checkout or
    // publishing. Only the governed YAML task can acquire feed credentials.
    let packages = Path.Combine(fixtureRoot, "nuget")
    Directory.CreateDirectory packages |> ignore
    let artifactVersion =
        packageVersion (File.ReadAllText(Path.Combine(fixtureRoot, "RELEASE_NOTES.md"))) "42" "0"
    let artifactPackage = Path.Combine(packages, $"DatatypeChannels.ASB.{artifactVersion}.nupkg")
    writePackage artifactPackage "DatatypeChannels.ASB" artifactVersion
    Directory.CreateDirectory(Path.Combine(fixtureRoot, "tests")) |> ignore
    let testLibrary = Path.Combine(fixtureRoot, "tests/DatatypeChannels.ASB.dll")
    File.WriteAllText(testLibrary, "fixture-library")
    let originalHash = packageHash artifactPackage
    File.WriteAllText(Path.Combine(fixtureRoot, "package.sha256"), originalHash)
    let releaseEnvironment =
        ["BUILD_REPOSITORY_NAME", repository; "BUILD_REASON", "Manual"
         "BUILD_SOURCEBRANCH", "refs/heads/master"; "RELEASE_REQUESTED", "true"
         "BUILD_BUILDID", "42"; "PACKAGE_PATCH_OFFSET", "0"
         "ARTIFACT_DIRECTORY", fixtureRoot; "INTEGRATION_SUCCEEDED", "true"]
    let invoke arguments environment =
        let start =
            ProcessStartInfo(Environment.ProcessPath, WorkingDirectory = fixtureRoot, UseShellExecute = false,
                             RedirectStandardOutput = true, RedirectStandardError = true)
        for argument in
            [System.Reflection.Assembly.GetEntryAssembly().Location
             Path.Combine(fixtureRoot, "build.fsx")] @ arguments do
            start.ArgumentList.Add argument
        // Never inherit usable publication or Azure configuration from the caller.
        for name in
            ["BUILD_REPOSITORY_NAME"; "BUILD_REASON"; "BUILD_SOURCEBRANCH"; "BUILD_BUILDID"
             "PACKAGE_PATCH_OFFSET"; "RELEASE_REQUESTED"; "INTEGRATION_SUCCEEDED"
             "ARTIFACT_DIRECTORY"; "CHECK_DIRECTORY"
             "SERVICE_BUS_NAMESPACE"; "AZURE_CLIENT_ID"; "AZURE_TENANT_ID"
             "AZURE_CLIENT_SECRET"; "AZURE_FEDERATED_TOKEN_FILE"] do
            start.Environment.Remove name |> ignore
        start.Environment["AZURE_CONFIG_DIR"] <- Path.Combine(fixtureRoot, "no-azure-session")
        // FSI uses the absolute installed host. No build, Git or Azure CLI is on PATH.
        start.Environment["PATH"] <- Path.Combine(fixtureRoot, "no-tools")
        for name, value in environment do start.Environment[name] <- value
        start.Environment["NUGET_REPO_URL"] <- ""
        start.Environment["NUGET_REPO_KEY"] <- ""
        use child = Process.Start start
        let output = child.StandardOutput.ReadToEndAsync()
        let errors = child.StandardError.ReadToEndAsync()
        if not (child.WaitForExit(120000)) then
            child.Kill(true)
            failwith "Build probe timed out."
        child.ExitCode, output.Result + errors.Result

    let expect name expectedExit message arguments environment =
        let code, output = invoke arguments environment
        if (code = 0) <> expectedExit || not (output.Contains(message: string)) then
            printfn "Build probe diagnostic: %s" output
        check name ((code = 0) = expectedExit && output.Contains message)
        output

    // No release notes or solution exist during introspection; dependency config remains.
    let notes = Path.Combine(fixtureRoot, "RELEASE_NOTES.md")
    let notesText = File.ReadAllText notes
    File.Delete notes
    expect "actual help without application settings or release notes" true "Target Module options" ["--help"] [] |> ignore
    let listing = expect "actual list advertises unified targets" true "integration" ["--list"] []
    check "list includes artifact publisher" (listing.Contains("publish") && listing.Contains("ci-package"))
    let graph =
        expect "actual graph without application settings or release notes" true "DependencyGraph for Target publish"
            ["-t"; "graph"; "publish"; "ci"; "integration"; "test"
             "official-compile"; "official-pack"; "official-stage"] []
    check "graph did not run build or cloud targets"
        (not (graph.Contains("Starting target 'ci-build'") || graph.Contains("Starting target 'integration'")))
    let info = Path.Combine(fixtureRoot, "targets.json")
    expect "FAKE machine-readable graph export" true "" ["--write-info"; info] [] |> ignore
    use document = JsonDocument.Parse(File.ReadAllText info)
    let targets =
        document.RootElement.GetProperty("targets").EnumerateArray()
        |> Seq.map (fun target -> target.GetProperty("name").GetString(), target)
        |> Map.ofSeq
    let dependencies name =
        targets[name].GetProperty("hardDependencies").EnumerateArray()
        |> Seq.map (fun target -> target.GetProperty("name").GetString())
        |> Set.ofSeq
    let rec closure name =
        dependencies name
        |> Set.fold (fun found dependency -> Set.union found (closure dependency)) (Set.singleton name)
    for KeyValue(name, target) in targets do
        check $"description for {name}"
            (not (String.IsNullOrWhiteSpace(target.GetProperty("description").GetString())))
    check "publish exact no-rebuild closure"
        (closure "publish" = set ["publish"; "publish-artifact"; "publish-check"])
    check "release exact no-rebuild closure"
        (closure "release" = set ["release"; "publish"; "publish-artifact"; "publish-check"])
    check "CI exact credential-free closure"
        (closure "ci" =
            set ["ci"; "ci-stage"; "ci-package"; "ci-build"; "ci-restore"; "ci-meta"; "check"; "ci-preflight"])
    check "official compilation stops before pack and stage"
        (closure "official-compile" =
            set [ "official-compile"; "signing-preflight"; "ci-build"; "ci-restore"
                  "ci-meta"; "check"; "ci-preflight" ])
    for name in [ "official-pack"; "official-stage"; "signing-preflight" ] do
        check $"{name} has a standalone real FAKE closure" (closure name = set [ name ])
    let softDependencies =
        targets["ci-preflight"].GetProperty("softDependencies").EnumerateArray()
        |> Seq.map (fun target -> target.GetProperty("name").GetString()) |> Set.ofSeq
    check "signing preflight ordered before compile without contaminating PR closure"
        (softDependencies = set [ "signing-preflight" ])
    check "integration exact tested-artifact closure"
        (closure "integration" = set ["integration"; "integration-artifact"; "check-trust"])
    check "pack has an explicit compiled-build dependency" (dependencies "ci-package" = set ["ci-build"])
    check "local test graph preserved" (closure "test" = set ["test"; "build"; "meta"; "restore"; "clean"])
    check "local package graph preserved" (closure "package" = set ["package"; "build"; "meta"; "restore"; "clean"])
    check "offline checks independent of build/auth" (closure "check" = set ["check"])
    File.WriteAllText(notes, notesText)

    expect "CI missing configuration fails before writing output" false
        "Configure ARTIFACT_DIRECTORY" ["-t"; "ci-preflight"] [] |> ignore
    let missingTool = Path.Combine(fixtureRoot, "missing-tool")
    let missingToolMessage =
        try run fixtureRoot missingTool []; ""
        with error -> error.Message
    check "missing preinstalled tool has explicit diagnostic"
        (missingToolMessage.Contains("Required preinstalled tool") && missingToolMessage.Contains("is unavailable"))
    check "preflight did not write build metadata"
        (not (File.Exists(Path.Combine(fixtureRoot, "Directory.Build.props"))))
    let windowsImage = "OneBranch signing verification requires the approved Windows image."
    // Windows passes the host gate and must still stop at CI configuration before building.
    expect "official compile fails closed before building" false
        (if isWindows then "Configure CHECK_DIRECTORY" else windowsImage)
        [ "-t"; "official-compile" ] releaseEnvironment |> ignore
    expect "single-target official compile keeps host and empty-directory gates" false
        (if isWindows then "requires empty artifact and signing directories" else windowsImage)
        [ "-s"; "-t"; "official-compile" ] releaseEnvironment |> ignore
    if isWindows then
        expect "trusted signing preflight accepts the Windows image" true ""
            [ "-t"; "signing-preflight" ] releaseEnvironment |> ignore
    else
        expect "signing preflight rejects non-Windows hosts" false windowsImage
            [ "-t"; "signing-preflight" ] releaseEnvironment |> ignore
    for target in [ "signing-preflight"; "official-compile"; "official-pack"; "official-stage" ] do
        expect $"{target} cannot bypass trust with single-target" false "Signing requires a trusted master run."
            [ "-s"; "-t"; target ] (releaseEnvironment @ [ ("BUILD_REASON", "PullRequest") ]) |> ignore
    expect "official pack cannot silently build missing signed inputs" false
        "resume targets never rebuild" [ "-t"; "official-pack" ] releaseEnvironment |> ignore
    expect "official stage refuses to reseal an existing artifact" false
        "Refusing to restage a sealed official artifact."
        [ "-t"; "official-stage" ] releaseEnvironment |> ignore
    File.Delete(Path.Combine(fixtureRoot, "package.sha256"))
    expect "official stage cannot silently build missing signed inputs" false
        "resume targets never rebuild" [ "-t"; "official-stage" ] releaseEnvironment |> ignore
    File.WriteAllText(Path.Combine(fixtureRoot, "package.sha256"), originalHash)
    check "official resume rejection wrote no build metadata"
        (not (File.Exists(Path.Combine(fixtureRoot, "Directory.Build.props"))))
    expect "release rejects unsigned package without requiring Git or a signer" false
        "Expected a signed NuGet package" [ "-t"; "publish" ] releaseEnvironment |> ignore
    expect "single-target publish cannot bypass signature verification" false
        "Expected a signed NuGet package" [ "-s"; "-t"; "publish" ] releaseEnvironment |> ignore
    expect "integration artifact gate rejects unsigned package" false "Expected a signed NuGet package"
        [ "-s"; "-t"; "integration-artifact" ] releaseEnvironment |> ignore
    check "publication preflight preserves exact tested package hash" (packageHash artifactPackage = originalHash)
    let binaryRejection =
        try Signing.verifyBinary testLibrary; ""
        with error -> error.Message
    // A missing tool or host refusal must not masquerade as a real Authenticode rejection.
    if isWindows then
        check "real Authenticode verifier rejects unsigned fixture"
            (binaryRejection = "powershell failed with exit code 1.")
    else
        check "non-Windows host refuses Authenticode verification"
            (binaryRejection = "Authenticode verification requires the approved Windows image.")
    let verifyCode, verifyOutput, verifyErrors =
        dotnetOutput fixtureRoot [ "nuget"; "verify"; "--all"; artifactPackage ]
    check "real dotnet NuGet verifier rejects unsigned fixture as NU3004"
        (verifyCode <> 0 && (verifyOutput + verifyErrors).Contains("NU3004"))
    // A marker or even a forged signature entry is not successful signature verification.
    use forged = ZipFile.Open(artifactPackage, ZipArchiveMode.Update)
    use marker = new StreamWriter(forged.CreateEntry(".signature.p7s").Open())
    marker.Write("signed=true")
    marker.Dispose()
    forged.Dispose()
    rejects "signature presence alone is not proof"
        (fun () -> Signing.verifyPackage artifactPackage)
    File.Delete artifactPackage
    writePackage artifactPackage "DatatypeChannels.ASB" artifactVersion
    File.WriteAllText(Path.Combine(fixtureRoot, "package.sha256"), packageHash artifactPackage)
    let copyFixture = Path.Combine(fixtureRoot, "copy-orchestration")
    Directory.CreateDirectory copyFixture |> ignore
    stageReleaseTools copyFixture
    let copyProbe = Path.Combine(copyFixture, "CopyProbe.fsx")
    File.WriteAllText(copyProbe, """
#load "build.fsx"
open System
open System.IO
open Build.Pipeline

// Byte-copy orchestration fixture only. No signatures are created or assumed valid.
let artifact = Path.Combine(Build.root, "drop")
Environment.SetEnvironmentVariable("ARTIFACT_DIRECTORY", artifact)
let input = signingDirectory ()
Directory.CreateDirectory input |> ignore
let product = "DatatypeChannels.ASB.dll"
let tests = "DatatypeChannels.ASB.Tests.dll"
for name in [ product; tests ] do File.WriteAllText(Path.Combine(input, name), "final-" + name)
for project, names in
    [ "src/DatatypeChannels.ASB", [ product ]
      "tests/DatatypeChannels.ASB.Tests", [ product; tests ] ] do
    for relative in [ "bin/Release/net10.0"; "bin/Release/net10.0/publish" ] do
        let directory = Path.Combine(Build.root, project, relative)
        Directory.CreateDirectory directory |> ignore
        for name in names do File.WriteAllText(Path.Combine(directory, name), "old")
let published = Path.Combine(Build.root, "tests/DatatypeChannels.ASB.Tests/bin/Release/net10.0/publish")
File.WriteAllText(Path.Combine(published, "ThirdParty.dll"), "do-not-resign")
// Windows and Unix apphost names; LICENSE proves other extensionless files still stage.
let appHosts = [ "DatatypeChannels.ASB.Tests.exe"; "DatatypeChannels.ASB.Tests" ]
for name in appHosts do File.WriteAllText(Path.Combine(published, name), "unused-apphost")
File.WriteAllText(Path.Combine(published, "LICENSE"), "keep")
copySignedBinaries ()
for path in Directory.GetFiles(Build.root, "*.dll", SearchOption.AllDirectories) do
    let name = Path.GetFileName path
    let expected = if name = "ThirdParty.dll" then "do-not-resign" else "final-" + name
    if File.ReadAllText path <> expected then failwith "Exact-byte propagation failed."
stageTestBinaries artifact
let staged = Path.Combine(artifact, "tests")
for name in [ product; tests; "ThirdParty.dll"; "LICENSE" ] do
    if File.ReadAllBytes(Path.Combine(staged, name)) <> File.ReadAllBytes(Path.Combine(published, name)) then
        failwith "Staging changed runtime bytes."
for name in appHosts do
    if File.Exists(Path.Combine(staged, name)) then failwith ("Unused apphost staged: " + name)
if Directory.Exists(Path.Combine(staged, "publish")) then
    failwith "Duplicate output staged."
printfn "PASS: byte-copy fixture only; not a successful signature or OneBranch signing execution"
    """)
    dotnet copyFixture [ "fsi"; copyProbe ]
    check "copy orchestration propagates exact bytes, preserves dependencies and stages runtime once" true
    expect "release requires successful integration" false "successful integration"
        ["-t"; "publish"] (releaseEnvironment @ [("INTEGRATION_SUCCEEDED", "false")]) |> ignore
    expect "release execution requires explicit opt-in" false "manual master run"
        ["-t"; "publish"] (releaseEnvironment @ [("RELEASE_REQUESTED", "false")]) |> ignore
    expect "fork execution cannot release" false "manual master run"
        ["-t"; "publish"] (releaseEnvironment @ [("BUILD_REPOSITORY_NAME", "fork/repo")]) |> ignore
    for reason in ["PullRequest"; "IndividualCI"] do
        expect $"{reason} execution cannot publish" false "manual master run"
            ["-t"; "publish"] (releaseEnvironment @ [("BUILD_REASON", reason)]) |> ignore
    for branch in ["refs/heads/feature"; "refs/tags/v3.1.42"] do
        expect $"{branch} execution cannot publish" false "manual master run" ["-t"; "publish"]
            (releaseEnvironment @ [("BUILD_SOURCEBRANCH", branch)]) |> ignore
    expect "single-target cannot bypass release guard" false "manual master run" ["-s"; "-t"; "publish"]
        (releaseEnvironment @ [("BUILD_REASON", "PullRequest")]) |> ignore
    expect "untrusted integration denied before tools" false "trusted master run"
        ["-t"; "integration"] (releaseEnvironment @ [("BUILD_REASON", "PullRequest")]) |> ignore
    expect "single-target cannot bypass integration guard" false "trusted master run"
        ["-s"; "-t"; "integration"] (releaseEnvironment @ [("BUILD_REASON", "PullRequest")]) |> ignore
    File.WriteAllText(testLibrary, "different-library")
    expect "different tested library rejected" false "differs from the integration test library"
        ["-t"; "publish"] releaseEnvironment |> ignore
    File.WriteAllText(testLibrary, "fixture-library")
    File.AppendAllText(artifactPackage, "changed bytes")
    expect "tampered package rejected before feed lookup" false "Package hash differs"
        ["-t"; "publish"] releaseEnvironment |> ignore
    let package = Path.Combine(fixtureRoot, "DatatypeChannels.ASB.3.1.42.nupkg")
    rejects "missing package" (fun () -> packageFile fixtureRoot "3.1.42" |> ignore)
    writePackage package "DatatypeChannels.ASB" "3.1.42"
    check "exact artifact accepted" (packageFile fixtureRoot "3.1.42" = package)
    rejects "wrong run version" (fun () -> packageFile fixtureRoot "3.1.43" |> ignore)
    let extra = Path.Combine(fixtureRoot, "extra.nupkg")
    File.Copy(package, extra)
    rejects "extra package rejected" (fun () -> packageFile fixtureRoot "3.1.42" |> ignore)
    File.Delete extra
    File.Delete package
    writePackage package "Other.Package" "3.1.42"
    rejects "wrong nuspec ID" (fun () -> packageFile fixtureRoot "3.1.42" |> ignore)
    File.Delete package
    writePackage package "DatatypeChannels.ASB" "3.1.43"
    rejects "wrong nuspec version" (fun () -> packageFile fixtureRoot "3.1.42" |> ignore)
    rejects "missing TRX" (fun () -> assertResults fixtureRoot)
    let results = Path.Combine(fixtureRoot, "tests.trx")
    writeResults results 2 2 2 0
    assertResults fixtureRoot
    check "passing integration results accepted" true
    for (name, total, executed, passed, failed) in
        [ "zero tests", 0, 0, 0, 0
          "failed tests", 2, 2, 1, 1
          "skipped tests", 2, 1, 1, 0
          "inconsistent counters", 0, 1, 0, 0
          "negative counters", -1, -1, -1, 0 ] do
        writeResults results total executed passed failed
        rejects name (fun () -> assertResults fixtureRoot)
finally
    Directory.Delete(fixtureRoot, true)

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
// Git for Windows defaults to core.autocrlf=true and the repository has no .gitattributes.
let readText name = File.ReadAllText(Path.Combine(root, name)).Replace("\r\n", "\n")
let readOptional name = if File.Exists(Path.Combine(root, name)) then readText name else ""

let official = readOptional ".pipelines/OneBranch.Official.yml"
let prYaml = readOptional ".pipelines/azure-pipelines-pr.yml"
let buildYaml = readOptional ".pipelines/build.yml"
let combinedYaml = String.concat "\n" [official; prYaml; buildYaml]
let pipelineFiles =
    let directory = Path.Combine(root, ".pipelines")
    if Directory.Exists directory then
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories) |> Array.map File.ReadAllText
    else [||]

for path in ["azure-pipelines.yml"; "azure-pipelines-pr.yml"; "eng/pipelines/build.yml"] do
    check $"pipeline YAML moved out of {path}" (not (File.Exists(Path.Combine(root, path))))
check "1ES official definition is retired"
    (not (File.Exists(Path.Combine(root, ".pipelines/azure-pipelines.yml"))))
check "OneBranch official definition exists" (official.Length > 0)
let dependabot = readOptional ".github/dependabot.yml"
check "Dependabot configuration retained"
    (dependabot =
        ("""version: 2
updates:
  - package-ecosystem: "github-actions"
    directory: "/"
    groups:
      github-actions:
        patterns: ["*"]
    schedule:
      interval: "weekly"
    cooldown:
      default-days: 7
""").Replace("\r\n", "\n"))

// These are repository contracts, not a YAML parser or template expansion engine.
let indent (line: string) = line.Length - line.TrimStart().Length

// A block is its header line plus the following blank or more deeply indented lines,
// including a key's compact sequence items written at the key's own indentation.
let blocksWhere (isHeader: string -> bool) (text: string) =
    let lines = text.Split('\n')
    let isItem (line: string) = line.TrimStart().StartsWith("- ")
    let within (header: string) (line: string) =
        String.IsNullOrWhiteSpace line || indent line > indent header
        || (indent line = indent header && isItem line && not (isItem header))
    lines
    |> Array.indexed
    |> Array.filter (fun (_, line) -> isHeader (line.TrimStart()))
    |> Array.map (fun (start, header) ->
        let body =
            lines[start + 1 ..] |> Array.takeWhile (within header)
            |> Array.rev |> Array.skipWhile String.IsNullOrWhiteSpace |> Array.rev
        start, String.concat "\n" (Array.append [| header |] body))

let blocks header text = blocksWhere ((=) header) text |> Array.map snd
let single header text = match blocks header text with [| block |] -> block | _ -> ""
let shape (block: string) = block.Split('\n') |> Array.map (fun line -> line.Trim()) |> Array.toList
let hasLines (expected: string list) block = expected |> List.forall (fun line -> List.contains line (shape block))
let isStep (line: string) =
    [ "- powershell:"; "- pwsh:"; "- script:"; "- bash:"; "- task:"; "- checkout:" ]
    |> List.exists (fun header -> line.StartsWith(header, StringComparison.Ordinal))
let fsiSteps text =
    blocksWhere isStep text |> Array.map snd |> Array.filter (fun step -> step.Contains("dotnet fsi build.fsx"))
let precedes (first: string) (second: string) (text: string) =
    let firstIndex = text.IndexOf(first, StringComparison.Ordinal)
    firstIndex >= 0 && firstIndex < text.IndexOf(second, StringComparison.Ordinal)
let inOrder markers text = markers |> List.pairwise |> List.forall (fun (first, second) -> precedes first second text)
let occurrences (token: string) (text: string) = text.Split(token).Length - 1

let buildStage = single "- stage: build" official
let buildJob = single "- job: build" buildStage
let integration = single "- stage: integration" official
let integrationJob = single "- job: integration" integration
let release = single "- stage: release" official

check "official extends the OneBranch governed cross-platform template"
    (official.Contains("extends:\n  template: v2/OneBranch.Official.CrossPlat.yml@templates\n  parameters:\n")
     && official.Contains("- repository: templates\n    type: git\n    name: OneBranch.Pipelines/GovernedTemplates\n"))
check "official stages are nested under extends parameters"
    (official.Contains("\n    stages:\n") && not (official.Contains("\nstages:")))
check "official declares the NonAzure release category"
    (official.Contains("\n  parameters:\n    release:\n      category: NonAzure\n"))
check "official does not reuse the PR build stage"
    (official.Length > 0 && not (official.Contains("build.yml@self")))
check "trusted definition disables PRs" (official.Contains("\npr: none\n"))
check "trusted triggers batched master only, never tags"
    (shape (single "trigger:" official) = ["trigger:"; "batch: true"; "branches:"; "include:"; "- master"]
     && not (official.Contains("refs/tags/") || official.Contains("\n  tags:")))
check "release default is off"
    (single "- name: publishPackage" official |> hasLines ["type: boolean"; "default: false"])
for token in [ "EsrpCodeSigning"; "1ES.Official.PipelineTemplate"; "NuGetAuthenticate@"; "ESRP_" ] do
    check $"no pipeline file references {token}"
        (pipelineFiles.Length > 0 && pipelineFiles |> Array.forall (fun text -> not (text.Contains token)))

check "official build job runs on the OneBranch Windows pool"
    (shape (single "pool:" buildJob) = ["pool:"; "type: windows"])
let binarySigning, packageSigning =
    match blocks "- task: onebranch.pipeline.signing@1" buildJob with
    | [| binaries; package |] -> binaries, package
    | _ -> "", ""
// The internal_azure_service profile is the silent fallback for a misspelled signing profile.
check "official build has exactly two OneBranch signing tasks, both in the build job"
    (binarySigning <> "" && occurrences "onebranch.pipeline.signing@" official = 2
     && pipelineFiles |> Array.forall (fun text -> not (text.Contains("internal_azure_service"))))
check "DLL signing uses the external_distribution profile on isolated first-party inputs"
    (binarySigning |> hasLines
        [ "command: sign"; "signing_profile: external_distribution"; "files_to_sign: '*.dll'"
          @"search_root: $(Build.SourcesDirectory)\out\drop.signing" ])
check "NuGet signing uses CP-401405 on the packed NuGet directory only"
    (packageSigning |> hasLines
        [ "command: sign"; "cp_code: CP-401405"; "files_to_sign: '*.nupkg'"
          @"search_root: $(Build.SourcesDirectory)\out\drop\nuget" ])
check "official build has native DLL and NuGet signing boundaries"
    (binarySigning <> ""
     && inOrder [ "dotnet fsi build.fsx -t official-compile"; binarySigning
                  "dotnet fsi build.fsx -t official-pack"; packageSigning
                  "dotnet fsi build.fsx -t official-stage" ] buildJob)
// build.fsx signs ARTIFACT_DIRECTORY + ".signing" and packs into ARTIFACT_DIRECTORY\nuget.
check "signing roots derive from the build artifact directory"
    (buildJob |> hasLines [ @"ob_outputDirectory: $(Build.SourcesDirectory)\out\drop" ]
     && fsiSteps buildJob |> Array.length = 3
     && fsiSteps buildJob |> Array.forall (hasLines [ "ARTIFACT_DIRECTORY: $(ob_outputDirectory)" ]))
check "official compile maps the external CHECK_DIRECTORY"
    (fsiSteps buildJob |> Array.exists (fun step ->
        step.Contains("-t official-compile")
        && hasLines [ @"CHECK_DIRECTORY: $(Agent.TempDirectory)\pipeline-contracts" ] step))
// check-trust reads only Build.* trust variables and Git ancestry, never the artifact.
let artifactSteps = fsiSteps official |> Array.filter (fun step -> not (step.Contains("-t check-trust")))
check "every official artifact step maps ARTIFACT_DIRECTORY"
    (artifactSteps.Length = 5 && fsiSteps official |> Array.length = 6
     && artifactSteps |> Array.forall (fun step -> step.Contains("ARTIFACT_DIRECTORY: ")))
check "integration and release read the downloaded drop"
    ([ integrationJob, "-t integration"; release, "-t publish" ]
     |> List.forall (fun (text, target) ->
        fsiSteps text |> Array.exists (fun step ->
            step.Contains target && hasLines [ @"ARTIFACT_DIRECTORY: $(Pipeline.Workspace)\drop" ] step)))
check "official signing cannot fall back to unsigned CI"
    (binarySigning <> "" && not (official.Contains("build.fsx -t ci") || official.Contains("continueOnError:")))

let trustedConditions =
    [ "and(succeeded(),"; "eq(variables['Build.Repository.Name'], 'Azure/DatatypeChannels.ASB')"
      "in(variables['Build.Reason'], 'IndividualCI', 'BatchedCI', 'Manual')"
      "eq(variables['Build.SourceBranch'], 'refs/heads/master')" ]
for name, stage in [ "build", buildStage; "integration", integration ] do
    let condition = single "condition: >-" stage
    check $"{name} stage requires trusted repository, reason and master"
        (trustedConditions |> List.forall (fun term -> condition.Contains term))

check "integration job runs on the OneBranch Windows pool"
    (shape (single "pool:" integrationJob) = ["pool:"; "type: windows"])
check "integration checks out full history without persisted credentials"
    (single "- checkout: self" integrationJob |> hasLines [ "fetchDepth: 0"; "persistCredentials: false" ])
let azureLogin = single "- task: AzureCLI@2" integrationJob
let download = single "- task: DownloadPipelineArtifact@2" integrationJob
check "integration verifies ancestry before Azure login"
    (azureLogin <> "" && inOrder [ "dotnet fsi build.fsx -t check-trust"; azureLogin ] integrationJob)
check "integration uses current drop"
    (download |> hasLines
        [ "buildType: current"; "artifactName: drop_build_build"; @"targetPath: $(Pipeline.Workspace)\drop" ]
     && inOrder [ download; azureLogin ] integrationJob)
check "Azure login does not export credentials"
    (azureLogin |> hasLines [ "addSpnToEnvironment: false"; "useGlobalConfig: false"; "scriptType: ps" ])
check "Azure connection is used only by integration"
    (occurrences "azureSubscription:" official = 1 && azureLogin.Contains("azureSubscription:"))
check "integration invokes the artifact graph" (azureLogin.Contains("dotnet fsi build.fsx -t integration"))
check "no missing-test success"
    (single "- task: PublishTestResults@2" integrationJob |> hasLines [ "failTaskOnMissingResultsFile: true" ])

check "release compiled only with explicit opt-in"
    (release <> "" && occurrences "- stage: release" official = 1
     && (single "- ${{ if eq(parameters.publishPackage, true) }}:" official).Contains(release))
check "release depends on both build and integration"
    (shape (single "dependsOn:" release) = ["dependsOn:"; "- build"; "- integration"])
let releaseCondition = single "condition: >-" release
check "release requires successful integration on a manual master run"
    ([ "eq(dependencies.integration.result, 'Succeeded')"; "eq(variables['Build.Reason'], 'Manual')"
       "eq(variables['Build.SourceBranch'], 'refs/heads/master')"
       "eq(variables['Build.Repository.Name'], 'Azure/DatatypeChannels.ASB')" ]
     |> List.forall (fun term -> releaseCondition.Contains term))
check "release targets the Production release environment"
    (release |> hasLines [ "ob_release_environment: Production" ])
// Environment approvals and checks apply only when OneBranch runs release as a deployment job.
check "release stage runs as a deployment job gated by the release environment"
    (single "variables:" release
     |> hasLines [ "ob_release_usedeploymentjob: true"; "ob_deploymentjob_environment: DatatypeChannels-ASB-Release" ])
check "release job runs on the OneBranch Windows release pool"
    (shape (single "pool:" release) = ["pool:"; "type: release"; "os: windows"])
check "release consumes same-run governed input"
    (single "- input: pipelineArtifact" release
     |> hasLines [ "artifactName: drop_build_build"; @"path: $(Pipeline.Workspace)\drop" ])
check "release has no checkout or replacement download"
    (release <> ""
     && not (release.Contains("checkout: self") || release.Contains("DownloadPipelineArtifact@")
             || release.Contains("download:")))
check "release uses artifact tools"
    (fsiSteps release |> Array.exists (fun step ->
        step.Contains("-t publish") && hasLines [ @"workingDirectory: $(Pipeline.Workspace)\drop" ] step))
check "release cannot rebuild or restore"
    (release <> ""
     && not (release.Contains(" build ") || release.Contains(" pack ") || release.Contains(" restore ")))
check "release maps successful stage prerequisite"
    (fsiSteps release |> Array.exists (hasLines [ "INTEGRATION_SUCCEEDED: 'true'"; "RELEASE_REQUESTED: 'true'" ]))
let push = single "- task: DotNetCoreCLI@2" release
check "governed push follows artifact validation"
    (push <> "" && inOrder [ "dotnet fsi build.fsx -t publish"; push ] release)
check "governed push uses only the validated package folder and external NuGet connection"
    (push |> hasLines
        [ "command: push"; "nuGetFeedType: external"; "publishFeedCredentials: DatatypeChannels-ASB-NuGetOrg"
          @"packagesToPush: $(Pipeline.Workspace)\drop\nuget\*.nupkg" ])
check "release credentials belong only to the governed task"
    (occurrences "publishFeedCredentials:" combinedYaml = 1 && push.Contains("publishFeedCredentials:"))
for token in [ "nuget push"; "--api-key"; "NUGET_API_KEY"; "NUGET_REPO_KEY"; "allowPackageConflicts"; "--skip-duplicate" ] do
    check $"governed release has no raw or conflict-tolerant publication via {token}"
        (push <> "" && not (combinedYaml.Contains(token, StringComparison.OrdinalIgnoreCase)))

// The owner's approval is the contiguous comment run immediately above each installer.
let sdkInstallers (text: string) =
    let lines = text.Split('\n')
    let isComment (line: string) = line.TrimStart().StartsWith("#")
    blocksWhere ((=) "- task: UseDotNet@2") text
    |> Array.map (fun (start, step) ->
        let comment = lines[.. start - 1] |> Array.rev |> Array.takeWhile isComment |> Array.rev
        String.concat "\n" comment, step)
let pinsSdkOutsideGlobalJson (step: string) =
    step.Contains("includePreviewVersions: true")
    || step.Split('\n') |> Array.exists (fun line -> line.TrimStart().StartsWith("version:"))
for name, text in
    [ "PR shared build", buildYaml; "official build", buildJob
      "integration", integrationJob; "release", release ] do
    let installer = match sdkInstallers text with [| found |] -> Some found | _ -> None
    check $"{name} installs the SDK pinned by global.json"
        (installer |> Option.exists (fun (_, step) ->
            step.Contains("packageType: sdk") && step.Contains("useGlobalJson: true")
            && not (pinsSdkOutsideGlobalJson step)))
    check $"{name} SDK download carries the owner approval warning"
        (installer |> Option.exists (fun (comment, _) ->
            comment.Contains("WARNING: Runtime SDK download, approved by the repository owner")))
    check $"{name} installs the SDK before its first FSI invocation"
        (precedes "task: UseDotNet@2" "dotnet fsi build.fsx" text)
check "release SDK resolves global.json from the drop"
    (sdkInstallers release
     |> Array.exists (fun (_, step) -> hasLines [ @"workingDirectory: $(Pipeline.Workspace)\drop" ] step))
let allSdkInstallers = sdkInstallers combinedYaml
check "SDK version is pinned only by global.json"
    (allSdkInstallers.Length = 4
     && allSdkInstallers.Length = occurrences "UseDotNet@" combinedYaml
     && allSdkInstallers |> Array.forall (snd >> pinsSdkOutsideGlobalJson >> not))
check "UseDotNet@2 is the only tool installer"
    (allSdkInstallers.Length = 4
     && not ([ "NuGetToolInstaller@"; "UsePythonVersion@"; "UseNode@"; "NodeTool@"
               "curl "; "wget "; "Invoke-WebRequest"; "dotnet-install" ]
             |> List.exists (fun installer -> combinedYaml.Contains installer)))
check "official scripts run on Windows PowerShell"
    (fsiSteps official |> Array.length = 6
     && fsiSteps official |> Array.forall (fun step ->
        step.TrimStart().StartsWith("- powershell: |")
        || (step.TrimStart().StartsWith("- task: AzureCLI@2") && hasLines [ "scriptType: ps" ] step))
     && not (official.Contains("- script:") || official.Contains("- bash:"))
     && pipelineFiles |> Array.forall (fun text -> not (text.Contains("pwsh") || text.Contains("scriptType: pscore"))))

check "unofficial PR template"
    (prYaml.Contains("template: v1/1ES.Unofficial.PipelineTemplate.yml@1esPipelines"))
check "PR approved template repository"
    (prYaml.Contains("repository: 1esPipelines\n    type: git")
     && prYaml.Contains("name: 1ESPipelineTemplates/1ESPipelineTemplates")
     && prYaml.Contains("ref: refs/tags/release"))
check "PR stages are nested under extends parameters"
    (prYaml.Contains("extends:\n  template:")
     && prYaml.Contains("\n  parameters:\n")
     && prYaml.Contains("\n    stages:\n")
     && not (prYaml.Contains("\nstages:")))
check "PR shares only build stage" (prYaml.Contains("- template: /.pipelines/build.yml@self"))
let sourceAnalysisPool =
    [ "sourceAnalysisPool:"; "name: $(PR_SOURCE_ANALYSIS_POOL_NAME)"
      "image: $(PR_SOURCE_ANALYSIS_POOL_IMAGE)"; "os: windows" ]
check "PR builds on the Linux pool; source analysis stays on Windows"
    (shape (single "pool:" prYaml) = ["pool:"; "name: $(PR_POOL_NAME)"; "image: $(PR_POOL_IMAGE)"; "os: linux"]
     && shape (single "sourceAnalysisPool:" prYaml) = sourceAnalysisPool)
for name, text in ["trusted", official; "PR", prYaml] do
    check $"{name} no copied Management resources"
        (text.Length > 0 && not (text.Contains("avs-management-") || text.Contains("Scripting Metadata")))

check "PR has no CI trigger" (prYaml.Contains("\ntrigger: none\n"))
check "PR targets master and skips drafts"
    (prYaml.Contains("\npr:\n  autoCancel: true\n  drafts: false\n  branches:\n    include:\n    - master"))
for forbidden in
    [ "AzureCLI@"; "azureSubscription:"; "NUGET_REPO_KEY"; "publishFeedCredentials:"; "- group:"; "environment:"
      "publishPackage"; "TRUSTED_"; "NuGetAuthenticate@"; "onebranch.pipeline.signing"
      "stage: integration"; "stage: release" ] do
    check $"PR/shared build cannot reference {forbidden}"
        (not (prYaml.Contains(forbidden, StringComparison.OrdinalIgnoreCase)
              || buildYaml.Contains(forbidden, StringComparison.OrdinalIgnoreCase)))
check "PR build stage is parameterless and shell-neutral"
    (buildYaml.Length > 0
     && not (buildYaml.Contains("parameters:") || buildYaml.Contains("powershell:") || buildYaml.Contains("pwsh")))
check "shared build invokes the CI graph"
    (single "- script: dotnet fsi build.fsx -t ci" buildYaml
     |> hasLines [ "ARTIFACT_DIRECTORY: $(Build.ArtifactStagingDirectory)/drop"
                   "CHECK_DIRECTORY: $(Agent.TempDirectory)/pipeline-contracts" ]
     && not (buildYaml.Contains("dotnet fsi tests/")))
check "governed artifact output"
    (buildYaml.Contains("templateContext:\n      outputs:\n      - output: pipelineArtifact")
     && buildYaml.Contains("artifactName: drop")
     && buildYaml.Contains("targetPath: $(Build.ArtifactStagingDirectory)/drop"))
check "PR inherits the SDK installer from the shared build"
    (prYaml.Contains("- template: /.pipelines/build.yml@self")
     && not (prYaml.Contains("UseDotNet@")) && sdkInstallers buildYaml |> Array.isEmpty |> not)

check "no direct artifact publisher"
    (not (combinedYaml.Contains("- publish:") || combinedYaml.Contains("PublishPipelineArtifact@")))
check "no SDL or signing bypass"
    (not (combinedYaml.Contains("skipSDL:") || combinedYaml.Contains("enabled: false")
          || combinedYaml.Contains("isProduction: false") || combinedYaml.Contains("sbomEnabled: false")))
check "no GitHub identity"
    (not (combinedYaml.Contains("AZURE_CLIENT_ID") || combinedYaml.Contains("id-token")))
check "shared logic exports no raw token" (not (combinedYaml.Contains("System.AccessToken")))
check "only build.fsx orchestrates the build"
    (not (File.Exists(Path.Combine(root, "eng/RunPipeline.fsx")))
     && not (File.Exists(Path.Combine(root, "eng/Pipeline.fsx")))
     && not (combinedYaml.Contains("RunPipeline.fsx")))
check "Actions Azure workflow retired" (not (File.Exists(Path.Combine(root, ".github/workflows/azure.datatypechannels.asb.yml"))))

let buildSource = readText "build.fsx"
check "CI restore explicitly consumes repository config"
    (buildSource.Contains("""["restore"; Pipeline.solution; "--configfile"; Pipeline.nugetConfig]"""))
check "both pack paths forbid rebuild and restore"
    (buildSource.Contains("""[ "pack"; library; "-c"; "Release"; "--no-build"; "--no-restore"; "--output"; packages ]"""))
check "CI versions test binaries despite test-local Directory.Build.props"
    (buildSource.Contains("""[ "publish"; Pipeline.solution; "-c"; "Release"; "--no-restore"; $"-p:Version={version}" ]"""))
check "signature checks invoke actual platform verifiers"
    (buildSource.Contains("Get-AuthenticodeSignature -LiteralPath")
     && buildSource.Contains("""[ "nuget"; "verify"; "--all"; path ]"""))
check "Authenticode verification runs on Windows PowerShell"
    (buildSource.Contains("run root \"powershell\"") && not (buildSource.Contains("\"pwsh\"")))
check "Authenticode verifier ignores an inherited PowerShell 7 module path"
    (buildSource.Contains(@"Import-Module -Name (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security')"))
check "Authenticode verifier requires the external_distribution Microsoft Corporation signer"
    (buildSource.Contains("$signature.SignerCertificate.Subject.StartsWith('CN=Microsoft Corporation,'"))
check "signing preflight fails fast off the Windows image"
    (buildSource.Contains("    Pipeline.Signing.assertTrusted ()\n    Pipeline.Signing.assertWindows ()\n"))
for token in [ "ESRP"; "requireConfiguration"; "NUGET_PUBLISH_SERVICE_CONNECTION"; "1ES.PublishNuGet" ] do
    check $"build.fsx no longer references {token}" (not (buildSource.Contains token))
check "local FAKE restore explicitly consumes repository config"
    (buildSource.Contains("ConfigFile = Some Pipeline.nugetConfig"))
check "no pipeline source override or FSI feed injection"
    (not (buildSource.Contains("NUGET_RESTORE_SOURCE") || combinedYaml.Contains("NUGET_RESTORE_SOURCE")
          || buildSource.Contains("\"--source\"") || buildSource.Contains("#i \"nuget:")))
check "no raw publisher or key lookup is hidden in the script"
    (not (buildSource.Contains("\"nuget\"; \"push\"") || buildSource.Contains("NUGET_REPO_KEY")))
printfn "%d checks passed" count
