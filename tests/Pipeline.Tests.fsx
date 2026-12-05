#!/usr/bin/env -S dotnet fsi
#load "../build.fsx"

open System
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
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

// Also pins the reason, so an unrelated crash cannot pass as the intended rejection.
let rejectsWith name (message: string) action =
    let failure = try action (); "" with error -> error.Message
    if not (failure.Contains message) then printfn "Rejection diagnostic: %s" failure
    check name (failure <> "" && failure.Contains message)

// The PR pipeline runs these checks on Linux; the promotion steps run on Windows.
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
check "manual master can promote" (canPromote repository "Manual" "refs/heads/master")
for reason in ["IndividualCI"; "BatchedCI"; "PullRequest"; "Schedule"; ""] do
    check $"{reason} cannot promote" (not (canPromote repository reason "refs/heads/master"))
check "tag cannot promote" (not (canPromote repository "Manual" "refs/tags/v3.1.1"))
check "fork cannot promote" (not (canPromote "fork/repo" "Manual" "refs/heads/master"))
check "manual opted-in master can release" (canRelease repository "Manual" "refs/heads/master" "true")
for reason in ["IndividualCI"; "BatchedCI"; "PullRequest"; "Schedule"] do
    check $"{reason} cannot release" (not (canRelease repository reason "refs/heads/master" "true"))
for requested in ["false"; ""; "$(RELEASE_REQUESTED)"] do
    check $"opt-in {requested} fails closed" (not (canRelease repository "Manual" "refs/heads/master" requested))
check "tag cannot release" (not (canRelease repository "Manual" "refs/tags/v3.1.1" "true"))
check "fork cannot release" (not (canRelease "fork/repo" "Manual" "refs/heads/master" "true"))

check "run-number version preserved" (packageVersion "### 3.1.0\n* note" "42" "0" = "3.1.42")
check "offset prevents cutover collisions" (packageVersion "### 3.1.0" "42" "1000" = "3.1.1042")
check "PR CI keeps a heading prerelease suffix" (packageVersion "### 1.0.0-beta-1" "7" "0" = "1.0.7-beta-1")
check "patch 65534 is the largest CI version" (packageVersion "### 3.1.0" "65000" "534" = "3.1.65534")
for number, offset in ["65535", "0"; "65000", "535"; "4294967295", "1"] do
    rejectsWith $"patch {number}+{offset} exceeds the assembly version limit" "65534"
        (fun () -> packageVersion "### 3.1.0" number offset |> ignore)
for number in [""; "0"; "-1"; "x"; "4294967296"] do
    rejects $"invalid build number {number}" (fun () -> packageVersion "### 3.1.0" number "0" |> ignore)
rejects "invalid notes" (fun () -> packageVersion "not a version" "1" "0" |> ignore)
check "release version uses the first numeric heading"
    (releaseVersion "### 3.1.0\n* note\n\n### 3.0.0\n* old" "42" "7" = "3.1.49")
for heading in ["### 1.0.0-beta-1"; "### 3.1.0+build.5"; "### 3.1.0-preview"] do
    rejectsWith $"preview/promotion reject suffixed heading {heading}" "numeric X.Y.Z heading"
        (fun () -> releaseVersion heading "42" "0" |> ignore)
rejectsWith "release version keeps the patch limit" "65534" (fun () -> releaseVersion "### 3.1.0" "65535" "0" |> ignore)
check "preview version appends only -preview" (previewOf "3.1.42" = "3.1.42-preview")
check "strip preview restores the release version" (stripPreview "3.1.42-preview" = "3.1.42")
for value in ["3.1.42"; "3.1.42-preview.1"; "3.1.42-Preview"; "v3.1.42-preview"; "3.1.42-preview\n"
              "3.1-preview"; "\u0663.1.42-preview"; "3.1.42-beta"; " 3.1.42-preview"; null] do
    rejectsWith $"strip preview rejects {value}" "X.Y.N-preview" (fun () -> stripPreview value |> ignore)

// A real PE with a numeric ProductVersion ("X.Y.Z+commit") stands in for the first-party DLL.
let fixtureLibrary = typeof<Farmer.ResourceId>.Assembly.Location
let fixtureBytes = File.ReadAllBytes fixtureLibrary
let fixtureVersion = FileVersionInfo.GetVersionInfo(fixtureLibrary).ProductVersion.Split('+')[0]
let fixturePreview = previewOf fixtureVersion
check "fixture DLL has a numeric X.Y.Z ProductVersion" (Regex.IsMatch(fixtureVersion, @"^[0-9]+\.[0-9]+\.[0-9]+\z"))
assertAssemblyVersion fixtureVersion fixtureLibrary
check "exact assembly version accepted" true
for expected in [ fixtureVersion.Substring(0, fixtureVersion.Length - 1); fixtureVersion + "0"
                  fixtureVersion + ".0"; fixturePreview; "" ] do
    rejectsWith $"assembly version {expected} is not an exact match" "does not match"
        (fun () -> assertAssemblyVersion expected fixtureLibrary)

check "namespace accepted" (namespaceFqdn "datatype-channels-ci.servicebus.windows.net" = "datatype-channels-ci.servicebus.windows.net")
for value in [""; "$(SERVICE_BUS_NAMESPACE)"; "Endpoint=sb://x"; "https://x.servicebus.windows.net"; "x.example.com"] do
    rejects $"invalid namespace {value}" (fun () -> namespaceFqdn value |> ignore)

let xml = XDocument.Parse(metadata "3.1.42" "A & B < C")
let property name = xml.Root.Element(XName.Get "PropertyGroup").Element(XName.Get name).Value
check "metadata version" (property "Version" = "3.1.42")
check "release notes XML escaped" (property "PackageReleaseNotes" = "A & B < C")
check "package author retained" (property "Authors" = "Eugene Tolmachev")
check "repository metadata retained" (property "RepositoryUrl" = "https://github.com/Azure/DatatypeChannels.ASB")

// Trimmed avs-oss build 1443 (a PR-definition run on a feature branch). GitHub repositories carry
// owner/name in repository.id and have no repository.name; enums are camelCase.
let realBuildJson = """{"triggerInfo":{},"id":1443,"buildNumber":"20261202.3","status":"completed","result":"succeeded","queueTime":"2026-12-02T20:52:56.72021Z","startTime":"2026-12-02T20:53:05.9182443Z","finishTime":"2026-12-02T21:02:12.611634Z","definition":{"drafts":[],"id":10,"name":"DatatypeChannels.ASB-PR","path":"\\","type":"build","queueStatus":"enabled","revision":7},"buildNumberRevision":3,"uri":"vstfs:///Build/Build/1443","sourceBranch":"refs/heads/larab-potential-memory","sourceVersion":"3db5890ab0301a214e818ba0fa5e4f99c4eee2cc","priority":"normal","reason":"manual","orchestrationPlan":{"planId":"4bf30802-f725-429d-8fe4-0eff23af7247"},"repository":{"id":"Azure/DatatypeChannels.ASB","type":"GitHub","url":"https://github.com:443/Azure/DatatypeChannels.ASB","clean":null,"checkoutSubmodules":false},"retainedByRelease":false,"triggeredByBuild":null,"appendCommitMessageToRunName":true}"""

let jsonString (value: string) = JsonValue.Create value :> JsonNode

let editJson (path: string list) (edit: JsonObject -> string -> unit) (json: string) =
    let root = JsonNode.Parse json
    let parent = path |> List.take (path.Length - 1) |> List.fold (fun (node: JsonNode) name -> node[name]) root
    edit (parent.AsObject()) (List.last path)
    root.ToJsonString()

let setJson path (value: JsonNode) json = editJson path (fun parent name -> parent[name] <- value) json
let removeJson path json = editJson path (fun parent name -> parent.Remove name |> ignore) json

let commit = "3db5890ab0301a214e818ba0fa5e4f99c4eee2cc"
let runId = 1443u
let goodRunJson =
    realBuildJson
    |> setJson [ "definition"; "name" ] (jsonString "DatatypeChannels.ASB-Preview")
    |> setJson [ "sourceBranch" ] (jsonString "refs/heads/master")
let runWith path value = setJson path (jsonString value) goodRunJson

check "real-shape trusted preview run accepted with its commit" (previewRunCommit runId goodRunJson = commit)
for reason in ["individualCI"; "batchedCI"; "manual"; "IndividualCI"; "Manual"] do
    check $"preview run reason {reason} accepted" (previewRunCommit runId (runWith [ "reason" ] reason) = commit)
rejectsWith "real build 1443 (PR definition, feature branch) rejected" "(definition, branch)"
    (fun () -> previewRunCommit runId realBuildJson |> ignore)
let oldShapeJson =
    setJson [ "repository" ] (JsonNode.Parse """{"name":"Azure/DatatypeChannels.ASB","type":"GitHub"}""") goodRunJson
let oldShapeMessage = try previewRunCommit runId oldShapeJson |> ignore; "" with error -> error.Message
printfn "Old repository.name fixture diagnostic: %s" oldShapeMessage
check "old repository.name-only shape rejected with a clear message"
    (oldShapeMessage = "Preview run 1443 cannot be promoted (repository.id missing).")
for name, json in
    [ "the PR definition", runWith [ "definition"; "name" ] "DatatypeChannels.ASB-PR"
      "the official definition", runWith [ "definition"; "name" ] "DatatypeChannels.ASB"
      "a feature branch", runWith [ "sourceBranch" ] "refs/heads/feature"
      "a PR merge ref", runWith [ "sourceBranch" ] "refs/pull/42/merge"
      "a tag", runWith [ "sourceBranch" ] "refs/tags/v3.1.1"
      "a failed result", runWith [ "result" ] "failed"
      "a partial success", runWith [ "result" ] "partiallySucceeded"
      "a canceled result", runWith [ "result" ] "canceled"
      "an incomplete status", runWith [ "status" ] "inProgress"
      "a pull request reason", runWith [ "reason" ] "pullRequest"
      "a schedule reason", runWith [ "reason" ] "schedule"
      "a fork repository", runWith [ "repository"; "id" ] "someone/DatatypeChannels.ASB"
      "a non-GitHub repository", runWith [ "repository"; "type" ] "TfsGit"
      "another run ID", setJson [ "id" ] (JsonValue.Create(runId + 1u) :> JsonNode) goodRunJson
      "a short commit", runWith [ "sourceVersion" ] "abc123" ] do
    rejects $"preview run with {name} rejected" (fun () -> previewRunCommit runId json |> ignore)
for name, json, message in
    [ "no repository.type", removeJson [ "repository"; "type" ] goodRunJson, "(repository.type missing)"
      "a null result", setJson [ "result" ] null goodRunJson, "(result missing)"
      "no definition", removeJson [ "definition" ] goodRunJson, "(definition.name missing)"
      "no source commit", removeJson [ "sourceVersion" ] goodRunJson, "no source commit"
      "an empty record", "{}", "(id missing, status missing"
      "a non-object record", "[]", "(id missing, status missing" ] do
    rejectsWith $"preview run with {name} rejected by name" message (fun () -> previewRunCommit runId json |> ignore)

// Trimmed avs-oss build 1443 timeline: stage, phase and job identifiers are <stage>[.<job>[.__default]];
// task records have a null identifier and their YAML displayName as name.
let realTimelineJson = """{"records":[{"previousAttempts":[],"id":"6884a131-87da-5381-61f3-d7acc3b91d76","parentId":null,"type":"Stage","name":"Build and package","refName":"Build","startTime":"2026-12-02T20:56:53.0333333Z","finishTime":"2026-12-02T21:02:12.1Z","currentOperation":null,"percentComplete":null,"state":"completed","result":"succeeded","resultCode":null,"changeId":102,"lastModified":"0001-01-01T00:00:00","workerName":null,"order":1,"details":null,"errorCount":0,"warningCount":0,"url":null,"log":null,"task":null,"attempt":1,"identifier":"Build"},{"previousAttempts":[],"id":"a11efe29-9b58-5a6c-3fa4-3e36996dcbd8","parentId":"6884a131-87da-5381-61f3-d7acc3b91d76","type":"Phase","name":"Build","refName":"Build","state":"completed","result":"succeeded","resultCode":null,"changeId":101,"order":1,"task":null,"attempt":1,"identifier":"Build.Build"},{"previousAttempts":[],"id":"3dc8fd7e-4368-5a92-293e-d53cefc8c4b3","parentId":"a11efe29-9b58-5a6c-3fa4-3e36996dcbd8","type":"Job","name":"Build","refName":"__default","state":"completed","result":"succeeded","resultCode":null,"changeId":100,"workerName":"avs-management-1es-arm64-pool-westus2 1","queueId":33,"order":1,"task":null,"attempt":1,"identifier":"Build.Build.__default"},{"previousAttempts":[],"id":"45862c6e-83c5-515f-73e2-e7009eff9f9b","parentId":"3dc8fd7e-4368-5a92-293e-d53cefc8c4b3","type":"Task","name":"Run unsigned PR build, check and package graph","refName":"CmdLine","state":"completed","result":"succeeded","resultCode":null,"changeId":49,"order":6,"task":{"id":"d9bafed4-0b18-4f58-968d-86655b4d2ce9","name":"CmdLine","version":"2.281.0"},"attempt":1,"identifier":null},{"previousAttempts":[],"id":"e05c7f1a-a1e1-5b5c-02b3-7d96b747b23a","parentId":"3dc8fd7e-4368-5a92-293e-d53cefc8c4b3","type":"Task","name":"Component Detection (auto-injected by policy)","refName":"__system_post_1","state":"completed","result":"skipped","resultCode":"Skipping step due to condition evaluation.","changeId":97,"order":23,"task":{"id":"f2f0881f-4b99-4a1c-80ea-f5b13fd6cec4","name":"ComponentGovernanceComponentDetection","version":"0.2621119.2"},"attempt":1,"identifier":null},{"previousAttempts":[],"id":"4d871c65-4d23-51b2-627a-318ca6c7808a","parentId":"9b7fc79e-6aca-5ace-3213-4f43c256f98e","type":"Checkpoint","name":"Checkpoint","refName":"Checkpoint","state":"completed","result":"succeeded","resultCode":null,"changeId":3,"task":null,"attempt":1,"identifier":"Checkpoint"}],"id":"4bf30802-f725-429d-8fe4-0eff23af7247","changeId":102,"lastChangedOn":"2026-12-02T21:02:12.16Z","url":"https://dev.azure.com/avs-oss/c12681cb-56b3-4846-8768-fb04c70b5507/_apis/build/builds/1443/Timeline/4bf30802-f725-429d-8fe4-0eff23af7247"}"""

let realRecords = timelineRecords realTimelineJson
check "real timeline job identifier is <stage>.<job>.__default"
    (realRecords |> List.exists (fun record ->
        record.RecordType = "Job" && record.Identifier = Some "Build.Build.__default"
        && record.ParentId = Some "a11efe29-9b58-5a6c-3fa4-3e36996dcbd8"))
check "real timeline tasks are named by displayName with no identifier"
    (realRecords |> List.exists (fun record ->
        record.RecordType = "Task" && record.Identifier = None
        && record.Name = Some "Run unsigned PR build, check and package graph"))
rejectsWith "real PR timeline 1443 has no integration and is rejected" "stage integration missing"
    (fun () -> assertPreviewTimeline runId realTimelineJson)

type TimelineFixture =
    { Key: string; Parent: string; Type: string; Name: string; Identifier: string; State: string; Result: string }

let recordKey (number: int) = $"00000000-0000-5000-8000-{number:D12}"
let timelineEntry number parent recordType name identifier =
    { Key = recordKey number; Parent = (if parent = 0 then null else recordKey parent); Type = recordType
      Name = name; Identifier = identifier; State = "completed"; Result = "succeeded" }

// The preview YAML as Azure DevOps reports it, in the real record shape.
let goodTimeline =
    [ timelineEntry 1 0 "Stage" "Build and package preview" "build"
      timelineEntry 2 1 "Phase" "build" "build.build"
      timelineEntry 3 2 "Job" "build" "build.build.__default"
      timelineEntry 4 3 "Task" "Build, check and package the preview" null
      timelineEntry 5 0 "Checkpoint" "Checkpoint" "Checkpoint"
      timelineEntry 6 0 "Stage" "Integration and preview publication" "integration"
      timelineEntry 7 6 "Phase" "integration" "integration.integration"
      timelineEntry 8 7 "Job" "integration" "integration.integration.__default"
      timelineEntry 9 8 "Task" "Require code already on master before Azure login" null
      timelineEntry 10 8 "Task" "Test the preview drop against the existing Service Bus namespace" null
      timelineEntry 11 8 "Task" "PublishTestResults" null
      timelineEntry 12 8 "Task" "Publish the tested preview to the preview feed" null ]

let timelineJson (records: TimelineFixture list) =
    let record (entry: TimelineFixture) =
        {| previousAttempts = [||]; id = entry.Key; parentId = entry.Parent; ``type`` = entry.Type
           name = entry.Name; refName = entry.Name; state = entry.State; result = entry.Result
           resultCode = (null: string); attempt = 1; identifier = entry.Identifier |}
    JsonSerializer.Serialize
        {| records = List.map record records; id = "4bf30802-f725-429d-8fe4-0eff23af7247"; changeId = 102 |}

let changeEntries (numbers: int list) change (records: TimelineFixture list) =
    let keys = numbers |> List.map recordKey
    records |> List.map (fun entry -> if List.contains entry.Key keys then change entry else entry)
let withoutEntries (numbers: int list) (records: TimelineFixture list) =
    records |> List.filter (fun entry -> not (List.contains entry.Key (List.map recordKey numbers)))
let finished result entry = { entry with State = "completed"; Result = result }
let integrationEntries = [ 6 .. 12 ]

assertPreviewTimeline runId (timelineJson goodTimeline)
check "tested and published preview timeline accepted" true
let capitalised =
    goodTimeline
    |> changeEntries [ 1 ] (fun entry -> { entry with Identifier = "Build" })
    |> changeEntries [ 6 ] (fun entry -> { entry with Identifier = "Integration" })
    |> changeEntries [ 8 ] (fun entry -> { entry with Identifier = "Integration.Integration.__default" })
assertPreviewTimeline runId (timelineJson capitalised)
check "stage and job identifiers compare case-insensitively" true
let publishTask = "task 'Publish the tested preview to the preview feed'"
for name, records, message in
    [ "integration stage skipped", changeEntries integrationEntries (finished "skipped") goodTimeline,
          "stage integration completed/skipped"
      "integration stage absent", withoutEntries integrationEntries goodTimeline, "stage integration missing"
      "publish task missing", withoutEntries [ 12 ] goodTimeline, $"{publishTask} missing"
      "publish task failed", changeEntries [ 12 ] (finished "failed") goodTimeline, $"{publishTask} completed/failed"
      "publish task skipped", changeEntries [ 12 ] (finished "skipped") goodTimeline, $"{publishTask} completed/skipped"
      "publish task canceled", changeEntries [ 12 ] (finished "canceled") goodTimeline, $"{publishTask} completed/canceled"
      "publish task still running", changeEntries [ 12 ] (fun entry -> { entry with State = "inProgress"; Result = null }) goodTimeline,
          $"{publishTask} inProgress/no result"
      "publish task duplicated", goodTimeline @ [ timelineEntry 13 8 "Task" "Publish the tested preview to the preview feed" null ],
          $"{publishTask} ambiguous"
      "publish task in the build job", changeEntries [ 12 ] (fun entry -> { entry with Parent = recordKey 3 }) goodTimeline,
          $"{publishTask} outside job integration.integration.__default"
      "integration test task skipped", changeEntries [ 10 ] (finished "skipped") goodTimeline,
          "task 'Test the preview drop against the existing Service Bus namespace' completed/skipped"
      "integration job failed", changeEntries [ 8 ] (finished "failed") goodTimeline,
          "job integration.integration.__default completed/failed"
      "integration job renamed", changeEntries [ 8 ] (fun entry -> { entry with Identifier = "integration.test.__default" }) goodTimeline,
          "job integration.integration.__default missing"
      "build stage partially succeeded", changeEntries [ 1 ] (finished "succeededWithIssues") goodTimeline,
          "stage build completed/succeededWithIssues" ] do
    rejectsWith $"preview timeline with {name} rejected" message
        (fun () -> assertPreviewTimeline runId (timelineJson records))
rejectsWith "timeline without records rejected by name" "timeline has no records"
    (fun () -> assertPreviewTimeline runId "{}")
rejectsWith "timeline record without a type rejected by name" "has no type"
    (fun () -> assertPreviewTimeline runId """{"records":[{"id":"x","name":"Build"}]}""")

let downloadUrl = "https://artprodcus3.artifacts.visualstudio.com/Aabc/def/_apis/artifact/xyz/content?format=zip"
let artifactJson (name: string) (url: string) =
    JsonSerializer.Serialize {| id = 7; name = name; resource = {| ``type`` = "PipelineArtifact"; downloadUrl = url |} |}
check "drop download URL accepted" (dropUrl (artifactJson "drop" downloadUrl) = Uri downloadUrl)
for name, json in
    [ "another artifact", artifactJson "results" downloadUrl
      "an HTTP URL", artifactJson "drop" (downloadUrl.Replace("https:", "http:"))
      "a foreign host", artifactJson "drop" "https://example.com/drop.zip"
      "a lookalike host", artifactJson "drop" "https://x.artifacts.visualstudio.com.example.com/drop.zip"
      "a non-default port", artifactJson "drop" "https://dev.azure.com:8443/drop.zip" ] do
    rejects $"drop download with {name} rejected" (fun () -> dropUrl json |> ignore)

let utf8 (text: string) = Encoding.UTF8.GetBytes text
let withBom (content: byte[]) = Array.append (Encoding.UTF8.GetPreamble()) content

let writeZip (stream: Stream) (entries: (string * byte[]) list) =
    use archive = new ZipArchive(stream, ZipArchiveMode.Create, true)
    for name, content in entries do
        use entry = archive.CreateEntry(name).Open()
        entry.Write(content, 0, content.Length)

let zipBytes entries =
    use buffer = new MemoryStream()
    writeZip buffer entries
    buffer.ToArray()

let zipEntries (bytes: byte[]) =
    use archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read)
    [ for entry in archive.Entries -> entry.FullName, entryBytes entry ]

let zipTimes (bytes: byte[]) =
    use archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read)
    [ for entry in archive.Entries -> entry.LastWriteTime ]

let entryOf name (entries: (string * byte[]) list) = entries |> List.find (fst >> (=) name) |> snd
let replaceEntry name content entries =
    entries |> List.map (fun (entry, bytes) -> if entry = name then entry, content else entry, bytes)

// BOM, non-ASCII text and a prose mention of the preview version must all survive promotion.
let nuspec id version =
    withBom (utf8 $"""<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>{id}</id>
    <version>{version}</version>
    <authors>Eugène Tolmachev</authors>
    <releaseNotes>Built as {fixturePreview} by the preview pipeline.</releaseNotes>
    <dependencies>
      <group targetFramework="net10.0">
        <dependency id="Azure.Messaging.ServiceBus" version="7.20.1" exclude="Build,Analyzers" />
      </group>
    </dependencies>
  </metadata>
</package>""")

let coreProperties version =
    utf8 $"""<?xml version="1.0" encoding="utf-8"?><coreProperties xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns="http://schemas.openxmlformats.org/package/2006/metadata/core-properties"><dc:creator>Eugène Tolmachev</dc:creator><dc:identifier>DatatypeChannels.ASB</dc:identifier><version>{version}</version><keywords>Azure Service Bus</keywords></coreProperties>"""

let corePropertiesName = "package/services/metadata/core-properties/0123456789abcdef0123456789abcdef.psmdcp"
let documentationName = "lib/net10.0/DatatypeChannels.ASB.xml"

// Mirrors dotnet pack's entry order. The XML doc mentions a <version> element that must not change.
let packageEntries id version (library: byte[]) =
    [ "_rels/.rels", utf8 "<Relationships />"
      NuspecEntry, nuspec id version
      LibraryEntry, library
      "lib/net10.0/DatatypeChannels.ASB.pdb", [| 0uy; 1uy; 2uy; 255uy |]
      documentationName, utf8 $"<doc><version>{fixturePreview}</version></doc>"
      "[Content_Types].xml", utf8 "<Types />"
      corePropertiesName, coreProperties version ]

let goodPreview = zipBytes (packageEntries PackageId fixturePreview fixtureBytes)
let previewName = $"DatatypeChannels.ASB.{fixturePreview}.nupkg"

let writeDrop (drop: string) (packageName: string) (package: byte[]) =
    Directory.CreateDirectory(Path.Combine(drop, "nuget")) |> ignore
    File.WriteAllBytes(Path.Combine(drop, "nuget", packageName), package)
    File.WriteAllText(Path.Combine(drop, "package.sha256"), hashBytes package)

let writePackage path id version =
    File.WriteAllBytes(path, zipBytes (packageEntries id version (utf8 "fixture-library")))

let writeResults path total executed passed failed =
    File.WriteAllText(path,
        $"<TestRun><ResultSummary><Counters total='{total}' executed='{executed}' passed='{passed}' failed='{failed}' /></ResultSummary></TestRun>")

let rec copyDirectory (source: string) (destination: string) =
    Directory.CreateDirectory destination |> ignore
    for file in Directory.GetFiles source do File.Copy(file, Path.Combine(destination, Path.GetFileName file))
    for directory in Directory.GetDirectories source do
        copyDirectory directory (Path.Combine(destination, Path.GetFileName directory))

let fixtureRoot =
    match fsi.CommandLineArgs |> Array.skip 1 with
    | [| directory |] -> Path.Combine(Path.GetFullPath directory, Guid.NewGuid().ToString("N"))
    | _ -> failwith "Provide a scratch directory outside the repository for artifact/result fixtures."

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

    // Drop extraction: Azure DevOps wraps the artifact in drop/; nothing may escape the target.
    let extractRoot = Path.Combine(fixtureRoot, "extract")
    let extractTo name entries =
        let destination = Path.Combine(extractRoot, name)
        use stream = new MemoryStream(zipBytes entries)
        extractDrop destination stream
        destination
    let wrapped = extractTo "wrapped" [ "drop/", [||]; "drop/nuget/a.nupkg", utf8 "a"; "drop/package.sha256", utf8 "h" ]
    check "wrapped drop folder is stripped"
        (File.ReadAllText(Path.Combine(wrapped, "nuget", "a.nupkg")) = "a"
         && not (Directory.Exists(Path.Combine(wrapped, "drop"))))
    let flat = extractTo "flat" [ "nuget/a.nupkg", utf8 "a" ]
    check "unwrapped drop extracts as-is" (File.ReadAllText(Path.Combine(flat, "nuget", "a.nupkg")) = "a")
    for name, entry in
        [ "parent traversal", "drop/../escape.txt"; "nested traversal", "drop/nuget/../../../escape.txt"
          "a rooted path", "/escape.txt"; "a drive path", "C:/escape.txt"; "backslash traversal", "drop/..\\escape.txt" ] do
        rejectsWith $"drop extraction rejects {name}" "unsafe path"
            (fun () -> extractTo name [ "drop/ok.txt", utf8 "ok"; entry, utf8 "x" ] |> ignore)
    check "no drop entry escaped its target"
        (not (File.Exists(Path.Combine(extractRoot, "escape.txt"))
              || File.Exists(Path.Combine(fixtureRoot, "escape.txt"))))
    rejectsWith "drop extraction rejects duplicate entries" "duplicate"
        (fun () -> extractTo "duplicate" [ "drop/a.txt", utf8 "a"; "drop/A.txt", utf8 "b" ] |> ignore)

    // Preview drop validation.
    let dropFixture name (packageName: string) (package: byte[]) =
        let drop = Path.Combine(fixtureRoot, "drops", name)
        writeDrop drop packageName package
        drop
    let goodDrop = dropFixture "good" previewName goodPreview
    check "valid preview drop accepted"
        (previewPackage goodDrop = (Path.Combine(goodDrop, "nuget", previewName), fixturePreview))
    let previewWith extra = zipBytes (packageEntries PackageId fixturePreview fixtureBytes @ extra)
    for name, packageName, package, message in
        [ "a release version", $"DatatypeChannels.ASB.{fixtureVersion}.nupkg",
              zipBytes (packageEntries PackageId fixtureVersion fixtureBytes), "X.Y.N-preview"
          "another prerelease", $"DatatypeChannels.ASB.{fixtureVersion}-beta.nupkg",
              zipBytes (packageEntries PackageId (fixtureVersion + "-beta") fixtureBytes), "X.Y.N-preview"
          "a signed package", previewName, previewWith [ ".signature.p7s", utf8 "signature" ], "must be unsigned"
          "duplicate entries", previewName, previewWith [ LibraryEntry, utf8 "shadow" ], "duplicate"
          "another package ID", previewName, zipBytes (packageEntries "Other.Package" fixturePreview fixtureBytes), "identity"
          "a misleading file name", "DatatypeChannels.ASB.9.9.9-preview.nupkg", goodPreview, "identity" ] do
        let drop = dropFixture name packageName package
        rejectsWith $"preview drop with {name} rejected" message (fun () -> previewPackage drop |> ignore)
    let tamperedDrop = dropFixture "hash" previewName goodPreview
    File.WriteAllText(Path.Combine(tamperedDrop, "package.sha256"), hashBytes [| 1uy |])
    rejectsWith "preview drop hash mismatch rejected" "hash differs" (fun () -> previewPackage tamperedDrop |> ignore)
    let crowdedDrop = dropFixture "crowded" previewName goodPreview
    File.WriteAllBytes(Path.Combine(crowdedDrop, "nuget", "Other.1.0.0-preview.nupkg"), goodPreview)
    rejectsWith "preview drop with two packages rejected" "exactly one package" (fun () -> previewPackage crowdedDrop |> ignore)

    // promote-fetch end to end with an injected Azure DevOps client.
    let buildUrl = $"https://dev.azure.com/avs-oss/Public/_apis/build/builds/{runId}?api-version=7.1"
    let timelineUrl = $"https://dev.azure.com/avs-oss/Public/_apis/build/builds/{runId}/timeline?api-version=7.1"
    let artifactUrl = $"https://dev.azure.com/avs-oss/Public/_apis/build/builds/{runId}/artifacts?artifactName=drop&api-version=7.1"
    let dropZip (packageName: string) (package: byte[]) =
        zipBytes [ "drop/", [||]; $"drop/nuget/{packageName}", package; "drop/package.sha256", utf8 (hashBytes package)
                   "drop/tests/DatatypeChannels.ASB.dll", fixtureBytes; "drop/build.fsx", utf8 "// tools" ]
    let fakeAzureDevOps (run: string) (timeline: string) (zip: byte[]) (requested: ResizeArray<string>) (uri: Uri) : Stream =
        requested.Add uri.AbsoluteUri
        match uri.AbsoluteUri with
        | url when url = buildUrl -> new MemoryStream(utf8 run) :> Stream
        | url when url = timelineUrl -> new MemoryStream(utf8 timeline) :> Stream
        | url when url = artifactUrl -> new MemoryStream(utf8 (artifactJson "drop" downloadUrl)) :> Stream
        | url when url = downloadUrl -> new MemoryStream(zip) :> Stream
        | url -> failwithf "Unexpected request %s" url
    let goodTimelineJson = timelineJson goodTimeline
    let fetchArtifact = Path.Combine(fixtureRoot, "promotion", "drop")
    let requested = ResizeArray()
    let promotion =
        fetchPreview (fakeAzureDevOps goodRunJson goodTimelineJson (dropZip previewName goodPreview) requested) runId fetchArtifact
    check "fetch reads the run, its timeline, then its drop artifact, then downloads it"
        (List.ofSeq requested = [ buildUrl; timelineUrl; artifactUrl; downloadUrl ])
    check "fetch records run, commit, versions and preview hash"
        (promotion = { PreviewRunId = runId; SourceVersion = commit; PreviewVersion = fixturePreview
                       PreviewSha256 = hashBytes goodPreview; Version = fixtureVersion })
    check "promotion.json round-trips" (readPromotion fetchArtifact = promotion)
    let promotionFields =
        use document = JsonDocument.Parse(File.ReadAllText(Path.Combine(fetchArtifact, "promotion.json")))
        set [ for field in document.RootElement.EnumerateObject() -> field.Name ]
    check "promotion.json uses the documented fields"
        (promotionFields = set ["previewRunId"; "sourceVersion"; "previewVersion"; "previewSha256"; "version"])
    check "fetch keeps the exact preview package beside the artifact"
        (Directory.GetFiles(previewDirectory fetchArtifact, "*", SearchOption.AllDirectories)
            = [| Path.Combine(previewDirectory fetchArtifact, previewName) |]
         && File.ReadAllBytes(Path.Combine(previewDirectory fetchArtifact, previewName)) = goodPreview)
    check "fetch leaves no package anywhere under the scanned artifact"
        (Directory.GetFiles(fetchArtifact, "*.nupkg", SearchOption.AllDirectories) |> Array.isEmpty)
    let fetchedLibrary = Path.Combine(signingDirectory fetchArtifact, "DatatypeChannels.ASB.dll")
    check "fetch isolates exactly the packaged DLL for signing"
        (Directory.GetFiles(signingDirectory fetchArtifact, "*", SearchOption.AllDirectories) = [| fetchedLibrary |]
         && File.ReadAllBytes fetchedLibrary = fixtureBytes)
    check "fetch writes only provenance into the artifact"
        (Directory.GetFileSystemEntries fetchArtifact |> Array.map Path.GetFileName = [| "promotion.json" |])
    let rejectedArtifact = Path.Combine(fixtureRoot, "promotion", "rejected")
    let rejectedRequests = ResizeArray()
    rejectsWith "fetch rejects a PR-definition run" "cannot be promoted" (fun () ->
        let prRun = runWith [ "definition"; "name" ] "DatatypeChannels.ASB-PR"
        let client = fakeAzureDevOps prRun goodTimelineJson (dropZip previewName goodPreview) rejectedRequests
        fetchPreview client runId rejectedArtifact |> ignore)
    check "a rejected run downloads and writes nothing"
        (List.ofSeq rejectedRequests = [ buildUrl ] && not (Directory.Exists rejectedArtifact)
         && not (Directory.Exists(signingDirectory rejectedArtifact))
         && not (Directory.Exists(previewDirectory rejectedArtifact)))
    check "a set preview run ID parses unchanged" (previewRunId (string runId) = runId)
    let unsetRequests = ResizeArray()
    rejectsWith "fetch rejects the unset preview run ID 0" "Set previewRunId to the avs-oss" (fun () ->
        let client = fakeAzureDevOps goodRunJson goodTimelineJson (dropZip previewName goodPreview) unsetRequests
        fetchPreview client (previewRunId "0") rejectedArtifact |> ignore)
    check "an unset run ID requests and writes nothing"
        (unsetRequests.Count = 0 && not (Directory.Exists rejectedArtifact)
         && not (Directory.Exists(signingDirectory rejectedArtifact))
         && not (Directory.Exists(previewDirectory rejectedArtifact)))
    let untestedRequests = ResizeArray()
    let untestedTimeline = timelineJson (changeEntries integrationEntries (finished "skipped") goodTimeline)
    rejectsWith "fetch rejects a succeeded run whose integration stage was deselected" "stage integration completed/skipped"
        (fun () ->
            let client = fakeAzureDevOps goodRunJson untestedTimeline (dropZip previewName goodPreview) untestedRequests
            fetchPreview client runId rejectedArtifact |> ignore)
    check "an untested run reads the timeline but never the drop, and writes nothing"
        (List.ofSeq untestedRequests = [ buildUrl; timelineUrl ] && not (Directory.Exists rejectedArtifact)
         && not (Directory.Exists(signingDirectory rejectedArtifact))
         && not (Directory.Exists(previewDirectory rejectedArtifact)))
    let mismatchedName = "DatatypeChannels.ASB.9.9.9-preview.nupkg"
    let mismatched = zipBytes (packageEntries PackageId "9.9.9-preview" fixtureBytes)
    rejectsWith "fetch rejects a packaged DLL whose version differs from the stripped version" "does not match"
        (fun () ->
            let client = fakeAzureDevOps goodRunJson goodTimelineJson (dropZip mismatchedName mismatched) (ResizeArray())
            fetchPreview client runId (Path.Combine(fixtureRoot, "promotion", "mismatched")) |> ignore)
    check "pack and stage read the preview from the .preview sibling"
        (previewCopy fetchArtifact promotion = Path.Combine(previewDirectory fetchArtifact, previewName))
    rejectsWith "a missing .preview sibling is rejected" "changed after promote-fetch"
        (fun () -> previewCopy rejectedArtifact promotion |> ignore)

    // promote-pack repack round trip on in-memory packages.
    let signedBytes = Array.append fixtureBytes (Array.create 64 7uy)
    let repackBytes (preview: byte[]) =
        use source = new MemoryStream(preview)
        use target = new MemoryStream()
        repack signedBytes promotion source target
        target.ToArray()
    let promoted = repackBytes goodPreview
    let before = zipEntries goodPreview
    let after = zipEntries promoted
    check "repack preserves entry names and order" (List.map fst before = List.map fst after)
    check "repack preserves entry timestamps" (zipTimes goodPreview = zipTimes promoted)
    let changed = List.zip before after |> List.filter (fun ((_, old), (_, value)) -> old <> value) |> List.map (fst >> fst)
    check "repack changes only the DLL, nuspec and psmdcp" (changed = [ NuspecEntry; LibraryEntry; corePropertiesName ])
    check "repacked DLL is the signed DLL" (entryOf LibraryEntry after = signedBytes)
    check "nuspec differs only in its version element" (entryOf NuspecEntry after = nuspec PackageId fixtureVersion)
    check "psmdcp differs only in its version element" (entryOf corePropertiesName after = coreProperties fixtureVersion)
    check "repacked package identity is the stripped version"
        (let path = Path.Combine(fixtureRoot, "identity.nupkg")
         File.WriteAllBytes(path, promoted)
         packageIdentity path = (PackageId, fixtureVersion))
    let versionless = packageEntries PackageId fixturePreview fixtureBytes |> replaceEntry corePropertiesName (utf8 "<coreProperties />")
    check "psmdcp without a version is copied unchanged"
        (entryOf corePropertiesName (zipEntries (repackBytes (zipBytes versionless))) = utf8 "<coreProperties />")
    let releaseNuspec = packageEntries PackageId fixturePreview fixtureBytes |> replaceEntry NuspecEntry (nuspec PackageId fixtureVersion)
    for name, entries, message in
        [ "a signed preview", packageEntries PackageId fixturePreview fixtureBytes @ [ ".signature.p7s", utf8 "s" ], "must be unsigned"
          "duplicate entries", packageEntries PackageId fixturePreview fixtureBytes @ [ NuspecEntry, utf8 "<x/>" ], "duplicate"
          "a nuspec without the preview version", releaseNuspec, "exactly once"
          "no DLL", packageEntries PackageId fixturePreview fixtureBytes |> List.filter (fst >> (<>) LibraryEntry), "has no" ] do
        rejectsWith $"repack rejects {name}" message (fun () -> repackBytes (zipBytes entries) |> ignore)

    // promote-stage comparison of the final package to the preview.
    let promotedRoot = Directory.CreateDirectory(Path.Combine(fixtureRoot, "promoted")).FullName
    let writeFixture name (bytes: byte[]) =
        let path = Path.Combine(promotedRoot, name)
        File.WriteAllBytes(path, bytes)
        path
    let previewFile = writeFixture "preview.nupkg" goodPreview
    let signedHash = hashBytes signedBytes
    assertPromoted previewFile (writeFixture "final.nupkg" promoted) signedHash promotion
    check "repacked package matches the preview" true
    assertPromoted previewFile (writeFixture "signed.nupkg" (zipBytes (after @ [ ".signature.p7s", utf8 "s" ]))) signedHash promotion
    check "a NuGet signature is the only entry promotion may add" true
    let latin1 (bytes: byte[]) = Encoding.Latin1.GetString bytes
    let edited (bytes: byte[]) (source: string) (target: string) = Encoding.Latin1.GetBytes((latin1 bytes).Replace(source, target))
    for name, change, message in
        [ "an extra entry", (fun entries -> entries @ [ "tools/install.ps1", utf8 "evil" ]), "entries differ"
          "a missing entry", List.filter (fst >> (<>) "[Content_Types].xml"), "entries differ"
          "changed documentation", replaceEntry documentationName (utf8 "<doc />"), "differs from the preview"
          "an unsigned DLL", replaceEntry LibraryEntry fixtureBytes, "differs from the preview"
          "another nuspec change", replaceEntry NuspecEntry (edited (nuspec PackageId fixtureVersion) "Tolmachev" "Mallory"), "differs from the preview"
          "another version", replaceEntry NuspecEntry (nuspec PackageId "9.9.9"), "differs from the preview"
          "a preview psmdcp", replaceEntry corePropertiesName (coreProperties fixturePreview), "differs from the preview" ] do
        let final = writeFixture $"{name}.nupkg" (zipBytes (change after))
        rejectsWith $"promoted package with {name} rejected" message
            (fun () -> assertPromoted previewFile final signedHash promotion)

    // preview-publish credentials: a private temp NuGet.config that is always removed.
    let feed = "https://pkgs.dev.azure.com/avs-oss/Public/_packaging/OSS-FSharp-Preview/nuget/v3/index.json"
    check "preview feed accepted" (previewFeed feed = feed)
    for value in [ feed.Replace("https:", "http:"); feed.Replace("/avs-oss/", "/other-org/")
                   feed.Replace("pkgs.dev.azure.com", "pkgs.dev.azure.com.example.com"); feed.Replace("/v3/", "/v2/")
                   feed + "?x=1"; "$(PREVIEW_FEED)"; ""; null ] do
        rejectsWith $"preview feed {value} rejected" "PREVIEW_FEED" (fun () -> previewFeed value |> ignore)
    let token = "fixture-token-" + Guid.NewGuid().ToString("N")
    let seenConfig = ref ""
    withFeedConfig feed token (fun path ->
        seenConfig.Value <- path
        let document = XDocument.Load path
        let adds (parent: string) =
            document.Descendants(XName.Get parent).Elements(XName.Get "add")
            |> Seq.map (fun add -> add.Attribute(XName.Get "key").Value, add.Attribute(XName.Get "value").Value)
            |> Seq.toList
        check "temporary NuGet.config clears inherited sources and names only the preview feed"
            (document.Descendants(XName.Get "packageSources").Elements() |> Seq.head |> fun first -> first.Name.LocalName = "clear"
             && adds "packageSources" = [ "preview", feed ])
        check "temporary NuGet.config carries the token only as the feed password"
            (adds "preview" |> List.contains ("ClearTextPassword", token))
        check "temporary NuGet.config lives outside the repository and the drop"
            (not (Path.GetFullPath(path).StartsWith(Build.root, StringComparison.OrdinalIgnoreCase)))
        let code, output, _ = dotnetOutput fixtureRoot [ "nuget"; "list"; "source"; "--configfile"; path; "--format"; "short" ]
        check "real NuGet reads the temporary config as exactly the preview feed"
            (code = 0 && output.Trim() = $"E {feed}" && not (output.Contains token)))
    check "temporary NuGet.config and its directory are deleted after the push"
        (seenConfig.Value <> "" && not (Directory.Exists(Path.GetDirectoryName seenConfig.Value)))
    let failedConfig = ref ""
    rejectsWith "a failed push still propagates" "push failed"
        (fun () -> withFeedConfig feed token (fun path -> failedConfig.Value <- path; failwith "push failed"))
    check "temporary NuGet.config is deleted when the push fails"
        (failedConfig.Value <> "" && not (Directory.Exists(Path.GetDirectoryName failedConfig.Value)))
    check "repository NuGet.config never receives the token" (not ((File.ReadAllText configPath).Contains token))

    // preview-integration and preview-publish verify the unsigned drop before any Azure call.
    let previewArtifact = Path.Combine(fixtureRoot, "preview-drop")
    writeDrop previewArtifact previewName goodPreview
    let testedLibrary = Path.Combine(previewArtifact, "tests", "DatatypeChannels.ASB.dll")
    Directory.CreateDirectory(Path.GetDirectoryName testedLibrary) |> ignore
    File.WriteAllBytes(testedLibrary, fixtureBytes)
    check "unsigned preview drop verifies with exact versions"
        (verifyPreviewArtifact fixtureVersion previewArtifact = Path.Combine(previewArtifact, "nuget", previewName))
    rejectsWith "preview drop of another run version rejected" "Expected exactly the package"
        (fun () -> verifyPreviewArtifact (fixtureVersion + "1") previewArtifact |> ignore)
    File.WriteAllBytes(testedLibrary, signedBytes)
    rejectsWith "preview drop whose tested DLL differs rejected" "differs from the integration test library"
        (fun () -> verifyPreviewArtifact fixtureVersion previewArtifact |> ignore)
    File.WriteAllBytes(testedLibrary, fixtureBytes)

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
             "ARTIFACT_DIRECTORY"; "CHECK_DIRECTORY"; "PREVIEW_RUN_ID"; "AVS_OSS_TOKEN"
             "PREVIEW_FEED"; "PREVIEW_FEED_TOKEN"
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
    let listing = expect "actual list advertises the preview targets" true "preview-integration" ["--list"] []
    check "list includes promotion and publication targets"
        (listing.Contains("promote-fetch") && listing.Contains("publish") && listing.Contains("ci-package"))
    let graph =
        expect "actual graph without application settings or release notes" true "DependencyGraph for Target publish"
            ["-t"; "graph"; "publish"; "ci"; "preview"; "preview-integration"; "preview-publish"
             "promote-fetch"; "promote-pack"; "promote-stage"; "test"] []
    check "graph did not run build, cloud or promotion targets"
        (not (graph.Contains("Starting target 'ci-build'") || graph.Contains("Starting target 'preview-integration'")
              || graph.Contains("Starting target 'promote-fetch'")))
    let info = Path.Combine(fixtureRoot, "targets.json")
    expect "FAKE machine-readable graph export" true "" ["--write-info"; info] [] |> ignore
    use document = JsonDocument.Parse(File.ReadAllText info)
    let targets =
        document.RootElement.GetProperty("targets").EnumerateArray()
        |> Seq.map (fun target -> target.GetProperty("name").GetString(), target)
        |> Map.ofSeq
    let names property name =
        targets[name].GetProperty(property: string).EnumerateArray()
        |> Seq.map (fun target -> target.GetProperty("name").GetString())
        |> Set.ofSeq
    let dependencies = names "hardDependencies"
    let rec closure name =
        dependencies name
        |> Set.fold (fun found dependency -> Set.union found (closure dependency)) (Set.singleton name)
    for KeyValue(name, target) in targets do
        check $"description for {name}"
            (not (String.IsNullOrWhiteSpace(target.GetProperty("description").GetString())))
    for name in [ "official-compile"; "official-pack"; "official-stage"; "signing-preflight"
                  "integration-artifact"; "integration"; "publish-artifact" ] do
        check $"retired target {name} is gone" (not (targets.ContainsKey name))
    check "publish exact no-rebuild closure" (closure "publish" = set ["publish"; "publish-check"])
    check "release exact no-rebuild closure" (closure "release" = set ["release"; "publish"; "publish-check"])
    check "CI exact credential-free closure"
        (closure "ci" =
            set ["ci"; "ci-stage"; "ci-package"; "ci-build"; "ci-restore"; "ci-meta"; "check"; "ci-preflight"])
    check "PR CI closure has no preview or promotion target"
        (closure "ci" |> Set.forall (fun name -> not (name.StartsWith "preview" || name.StartsWith "promote")))
    check "preview exact closure"
        (closure "preview" =
            set [ "preview"; "preview-stage"; "preview-package"; "preview-preflight"; "ci-build"; "ci-restore"
                  "ci-meta"; "check"; "ci-preflight" ])
    check "preview never runs the PR package or stage targets"
        (not (Set.contains "ci-package" (closure "preview") || Set.contains "ci-stage" (closure "preview")))
    check "preview packs only compiled output after its version preflight"
        (dependencies "preview-package" = set ["ci-build"; "preview-preflight"])
    check "preview version preflight is ordered first without entering the PR closure"
        (names "softDependencies" "ci-preflight" = set ["preview-preflight"]
         && names "softDependencies" "check" = set ["preview-preflight"])
    check "preview integration exact closure" (closure "preview-integration" = set ["preview-integration"; "check-trust"])
    check "preview publication exact closure" (closure "preview-publish" = set ["preview-publish"; "check-trust"])
    let buildTargets =
        set [ "clean"; "restore"; "build"; "test"; "package"; "meta"; "check"; "ci-meta"; "ci-restore"; "ci-build"
              "ci-package"; "ci-stage"; "preview-package"; "preview-stage"; "preview-integration" ]
    for name in [ "promote-fetch"; "promote-pack"; "promote-stage" ] do
        check $"{name} has a standalone closure between signing tasks" (closure name = set [ name ])
    for name in [ "promote-fetch"; "promote-pack"; "promote-stage"; "publish"; "release" ] do
        check $"{name} closure never restores, builds, packs or tests" (Set.intersect (closure name) buildTargets |> Set.isEmpty)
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
    let buildNumber = [ "BUILD_BUILDID", "42"; "PACKAGE_PATCH_OFFSET", "0" ]
    expect "preview preflight accepts the numeric release notes heading" true ""
        [ "-t"; "preview-preflight" ] buildNumber |> ignore
    expect "preview preflight enforces the assembly patch limit" false "65534"
        [ "-t"; "preview-preflight" ] [ "BUILD_BUILDID", "65535"; "PACKAGE_PATCH_OFFSET", "0" ] |> ignore
    File.WriteAllText(notes, "### 3.2.0-beta.1\n* suffixed\n\n" + notesText)
    expect "preview preflight rejects a suffixed heading before building" false "numeric X.Y.Z heading"
        [ "-t"; "preview-preflight" ] buildNumber |> ignore
    File.WriteAllText(notes, notesText)
    check "preflights did not write build metadata"
        (not (File.Exists(Path.Combine(fixtureRoot, "Directory.Build.props"))))

    let trustedEnvironment =
        [ "BUILD_REPOSITORY_NAME", repository; "BUILD_SOURCEBRANCH", "refs/heads/master"
          "BUILD_BUILDID", "42"; "PACKAGE_PATCH_OFFSET", "0"; "ARTIFACT_DIRECTORY", previewArtifact ]
    for target in [ "preview-integration"; "preview-publish" ] do
        for arguments in [ [ "-t"; target ]; [ "-s"; "-t"; target ] ] do
            let command = String.concat " " arguments
            expect $"untrusted {command} denied before tools" false "trusted master run"
                arguments (trustedEnvironment @ [ "BUILD_REASON", "PullRequest" ]) |> ignore
        expect $"{target} checks master ancestry before reading the drop" false "Required preinstalled tool 'git'"
            [ "-s"; "-t"; target ] (trustedEnvironment @ [ "BUILD_REASON", "BatchedCI" ]) |> ignore

    let windowsImage = "OneBranch signing verification requires the approved Windows image."
    let promotionEnvironment artifact =
        [ "BUILD_REPOSITORY_NAME", repository; "BUILD_REASON", "Manual"
          "BUILD_SOURCEBRANCH", "refs/heads/master"; "ARTIFACT_DIRECTORY", artifact ]
    for target in [ "promote-fetch"; "promote-pack"; "promote-stage" ] do
        for reason in [ "BatchedCI"; "PullRequest" ] do
            expect $"{reason} cannot {target}, even single-target" false "trusted manual master run"
                [ "-s"; "-t"; target ] (promotionEnvironment fetchArtifact @ [ "BUILD_REASON", reason ]) |> ignore
    let freshArtifact = Path.Combine(fixtureRoot, "promotion", "fresh")
    if isWindows then
        expect "promote-fetch requires an empty artifact directory" false "empty artifact, signing and preview"
            [ "-t"; "promote-fetch" ] (promotionEnvironment fetchArtifact) |> ignore
        let occupied = Path.Combine(fixtureRoot, "promotion", "occupied")
        Directory.CreateDirectory(previewDirectory occupied) |> ignore
        File.WriteAllText(Path.Combine(previewDirectory occupied, "stale.nupkg"), "stale")
        expect "promote-fetch requires an empty preview directory" false "empty artifact, signing and preview"
            [ "-t"; "promote-fetch" ] (promotionEnvironment occupied) |> ignore
        expect "promote-fetch requires the preview run ID before any request" false "Configure PREVIEW_RUN_ID"
            [ "-t"; "promote-fetch" ] (promotionEnvironment freshArtifact) |> ignore
        expect "promote-fetch requires a numeric preview run ID" false "PREVIEW_RUN_ID must be an unsigned"
            [ "-t"; "promote-fetch" ] (promotionEnvironment freshArtifact @ [ "PREVIEW_RUN_ID", "latest" ]) |> ignore
        expect "promote-fetch rejects the unset preview run ID 0 before the token" false "Set previewRunId"
            [ "-t"; "promote-fetch" ] (promotionEnvironment freshArtifact @ [ "PREVIEW_RUN_ID", "0" ]) |> ignore
        expect "promote-fetch requires the avs-oss token before any request" false "Configure AVS_OSS_TOKEN"
            [ "-t"; "promote-fetch" ] (promotionEnvironment freshArtifact @ [ "PREVIEW_RUN_ID", "1432" ]) |> ignore
    else
        expect "promote-fetch refuses non-Windows hosts" false windowsImage
            [ "-t"; "promote-fetch" ] (promotionEnvironment freshArtifact) |> ignore
    check "rejected promote-fetch wrote nothing" (not (Directory.Exists freshArtifact))

    expect "promote-pack cannot run without fetched signing input" false "run promote-fetch first"
        [ "-t"; "promote-pack" ] (promotionEnvironment freshArtifact) |> ignore
    let wrongVersion = Path.Combine(fixtureRoot, "promotion", "wrong-version")
    // promote-fetch output spans the artifact and its .signing and .preview siblings.
    let copyFetched destination =
        copyDirectory fetchArtifact destination
        copyDirectory (signingDirectory fetchArtifact) (signingDirectory destination)
        copyDirectory (previewDirectory fetchArtifact) (previewDirectory destination)
    copyFetched wrongVersion
    File.Copy(typeof<Fake.Core.TargetParameter>.Assembly.Location,
              Path.Combine(signingDirectory wrongVersion, "DatatypeChannels.ASB.dll"), true)
    expect "promote-pack rejects a signed DLL of another version before Authenticode" false "does not match"
        [ "-t"; "promote-pack" ] (promotionEnvironment wrongVersion) |> ignore
    expect "promote-pack verifies the DLL signature before repacking" false
        (if isWindows then "powershell" else "Authenticode verification requires the approved Windows image.")
        [ "-t"; "promote-pack" ] (promotionEnvironment fetchArtifact) |> ignore
    check "rejected promote-pack wrote no package" (not (Directory.Exists(Path.Combine(fetchArtifact, "nuget"))))
    let staged = Path.Combine(fixtureRoot, "promotion", "staged")
    copyFetched staged
    Directory.CreateDirectory(Path.Combine(staged, "nuget")) |> ignore
    expect "promote-pack refuses to repack an existing package" false "Refusing to repack"
        [ "-t"; "promote-pack" ] (promotionEnvironment staged) |> ignore
    let unsignedFinal = Path.Combine(staged, "nuget", $"DatatypeChannels.ASB.{fixtureVersion}.nupkg")
    File.WriteAllBytes(unsignedFinal, promoted)
    expect "promote-stage requires a NuGet-signed package" false "Expected a signed NuGet package"
        [ "-t"; "promote-stage" ] (promotionEnvironment staged) |> ignore
    File.WriteAllText(Path.Combine(staged, "package.sha256"), packageHash unsignedFinal)
    expect "promote-stage refuses to reseal an artifact" false "Refusing to restage"
        [ "-t"; "promote-stage" ] (promotionEnvironment staged) |> ignore

    // The release job runs build.fsx from the promoted drop; its BUILD_BUILDID is the msazure run's.
    let releaseArtifact = Path.Combine(fixtureRoot, "release-drop")
    let releasePackage = Path.Combine(releaseArtifact, "nuget", $"DatatypeChannels.ASB.{fixtureVersion}.nupkg")
    writeDrop releaseArtifact (Path.GetFileName releasePackage) promoted
    writePromotion releaseArtifact promotion
    let releaseEnvironment =
        [ "BUILD_REPOSITORY_NAME", repository; "BUILD_REASON", "Manual"
          "BUILD_SOURCEBRANCH", "refs/heads/master"; "RELEASE_REQUESTED", "true"
          "ARTIFACT_DIRECTORY", releaseArtifact ]
    for buildId in [ []; [ "BUILD_BUILDID", "99999"; "PACKAGE_PATCH_OFFSET", "0" ] ] do
        expect $"publish validates the promotion.json version with {buildId}" false "Expected a signed NuGet package"
            [ "-t"; "publish" ] (releaseEnvironment @ buildId) |> ignore
    expect "single-target publish cannot bypass signature verification" false "Expected a signed NuGet package"
        [ "-s"; "-t"; "publish" ] releaseEnvironment |> ignore
    expect "release no longer needs INTEGRATION_SUCCEEDED" false "Expected a signed NuGet package"
        [ "-t"; "publish" ] (releaseEnvironment @ [ "INTEGRATION_SUCCEEDED", "false" ]) |> ignore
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
    writePromotion releaseArtifact { promotion with PreviewVersion = "9.9.9-preview"; Version = "9.9.9" }
    expect "publish rejects a package that is not the promoted version" false "Expected exactly the package"
        [ "-t"; "publish" ] releaseEnvironment |> ignore
    writePromotion releaseArtifact promotion
    let releaseHash = packageHash releasePackage
    File.AppendAllText(releasePackage, "changed bytes")
    expect "tampered promoted package rejected" false "Package hash differs"
        [ "-t"; "publish" ] releaseEnvironment |> ignore
    File.WriteAllBytes(releasePackage, promoted)
    check "publication preflight preserves the exact promoted package" (packageHash releasePackage = releaseHash)

    let binaryRejection =
        try Signing.verifyBinary fixtureLibrary; ""
        with error -> error.Message
    // A missing tool or host refusal must not masquerade as a real Authenticode rejection.
    if isWindows then
        check "real Authenticode verifier rejects an unsigned DLL"
            (binaryRejection = "powershell failed with exit code 1.")
    else
        check "non-Windows host refuses Authenticode verification"
            (binaryRejection = "Authenticode verification requires the approved Windows image.")
    let verifyCode, verifyOutput, verifyErrors =
        dotnetOutput fixtureRoot [ "nuget"; "verify"; "--all"; releasePackage ]
    check "real dotnet NuGet verifier rejects unsigned fixture as NU3004"
        (verifyCode <> 0 && (verifyOutput + verifyErrors).Contains("NU3004"))
    // A marker or even a forged signature entry is not successful signature verification.
    let forged = writeFixture "forged.nupkg" (zipBytes (after @ [ ".signature.p7s", utf8 "signed=true" ]))
    rejects "signature presence alone is not proof" (fun () -> Signing.verifyPackage forged)

    let copyFixture = Path.Combine(fixtureRoot, "copy-orchestration")
    Directory.CreateDirectory copyFixture |> ignore
    stageReleaseTools copyFixture
    let copyProbe = Path.Combine(copyFixture, "CopyProbe.fsx")
    File.WriteAllText(copyProbe, """
#load "build.fsx"
open System.IO
open Build.Pipeline

// Byte-copy staging fixture only; no build output or signature is involved.
let artifact = Path.Combine(Build.root, "drop")
let published = Path.Combine(Build.root, "tests/DatatypeChannels.ASB.Tests/bin/Release/net10.0/publish")
Directory.CreateDirectory published |> ignore
for name in [ "DatatypeChannels.ASB.dll"; "DatatypeChannels.ASB.Tests.dll"; "ThirdParty.dll"; "LICENSE" ] do
    File.WriteAllText(Path.Combine(published, name), "runtime-" + name)
// Windows and Unix apphost names; LICENSE proves other extensionless files still stage.
let appHosts = [ "DatatypeChannels.ASB.Tests.exe"; "DatatypeChannels.ASB.Tests" ]
for name in appHosts do File.WriteAllText(Path.Combine(published, name), "unused-apphost")
stageTestBinaries artifact
let staged = Path.Combine(artifact, "tests")
for name in [ "DatatypeChannels.ASB.dll"; "DatatypeChannels.ASB.Tests.dll"; "ThirdParty.dll"; "LICENSE" ] do
    if File.ReadAllBytes(Path.Combine(staged, name)) <> File.ReadAllBytes(Path.Combine(published, name)) then
        failwith "Staging changed runtime bytes."
for name in appHosts do
    if File.Exists(Path.Combine(staged, name)) then failwith ("Unused apphost staged: " + name)
if Directory.Exists(Path.Combine(staged, "publish")) then
    failwith "Duplicate output staged."
    """)
    dotnet copyFixture [ "fsi"; copyProbe ]
    check "test staging copies exact runtime bytes once and drops unused apphosts" true

    let packageRoot = Directory.CreateDirectory(Path.Combine(fixtureRoot, "package-file")).FullName
    let package = Path.Combine(packageRoot, "DatatypeChannels.ASB.3.1.42.nupkg")
    rejects "missing package" (fun () -> packageFile packageRoot "3.1.42" |> ignore)
    writePackage package "DatatypeChannels.ASB" "3.1.42"
    check "exact artifact accepted" (packageFile packageRoot "3.1.42" = package)
    rejects "wrong run version" (fun () -> packageFile packageRoot "3.1.43" |> ignore)
    let extra = Path.Combine(packageRoot, "extra.nupkg")
    File.Copy(package, extra)
    rejects "extra package rejected" (fun () -> packageFile packageRoot "3.1.42" |> ignore)
    File.Delete extra
    File.Delete package
    writePackage package "Other.Package" "3.1.42"
    rejects "wrong nuspec ID" (fun () -> packageFile packageRoot "3.1.42" |> ignore)
    File.Delete package
    writePackage package "DatatypeChannels.ASB" "3.1.43"
    rejects "wrong nuspec version" (fun () -> packageFile packageRoot "3.1.42" |> ignore)
    rejects "missing TRX" (fun () -> assertResults packageRoot)
    let results = Path.Combine(packageRoot, "tests.trx")
    writeResults results 2 2 2 0
    assertResults packageRoot
    check "passing integration results accepted" true
    for (name, total, executed, passed, failed) in
        [ "zero tests", 0, 0, 0, 0
          "failed tests", 2, 2, 1, 1
          "skipped tests", 2, 1, 1, 0
          "inconsistent counters", 0, 1, 0, 0
          "negative counters", -1, -1, -1, 0 ] do
        writeResults results total executed passed failed
        rejects name (fun () -> assertResults packageRoot)
finally
    Directory.Delete(fixtureRoot, true)

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
// Git for Windows defaults to core.autocrlf=true and the repository has no .gitattributes.
let readText name = File.ReadAllText(Path.Combine(root, name)).Replace("\r\n", "\n")
let readOptional name = if File.Exists(Path.Combine(root, name)) then readText name else ""

let official = readOptional ".pipelines/OneBranch.Official.yml"
let previewYaml = readOptional ".pipelines/azure-pipelines-preview.yml"
let prYaml = readOptional ".pipelines/azure-pipelines-pr.yml"
let buildYaml = readOptional ".pipelines/build.yml"
let combinedYaml = String.concat "\n" [official; previewYaml; prYaml; buildYaml]
let pipelineFiles =
    let directory = Path.Combine(root, ".pipelines")
    if Directory.Exists directory then
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories) |> Array.map File.ReadAllText
    else [||]

for path in ["azure-pipelines.yml"; "azure-pipelines-pr.yml"; "eng/pipelines/build.yml"] do
    check $"pipeline YAML moved out of {path}" (not (File.Exists(Path.Combine(root, path))))
check "1ES official definition is retired"
    (not (File.Exists(Path.Combine(root, ".pipelines/azure-pipelines.yml"))))
let pipelineNames = Directory.GetFiles(Path.Combine(root, ".pipelines")) |> Array.map Path.GetFileName |> set
check "pipeline directory holds exactly the PR, preview and promotion definitions"
    (pipelineNames = set ["azure-pipelines-pr.yml"; "build.yml"; "azure-pipelines-preview.yml"; "OneBranch.Official.yml"])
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
let fsiTargets text =
    fsiSteps text
    |> Array.map (fun step -> Regex.Match(step, @"dotnet fsi build\.fsx -t ([a-z-]+)").Groups[1].Value)
    |> Array.toList
let precedes (first: string) (second: string) (text: string) =
    let firstIndex = text.IndexOf(first, StringComparison.Ordinal)
    firstIndex >= 0 && firstIndex < text.IndexOf(second, StringComparison.Ordinal)
let inOrder markers text = markers |> List.pairwise |> List.forall (fun (first, second) -> precedes first second text)
let occurrences (token: string) (text: string) = text.Split(token).Length - 1

// The owner's approval is the contiguous comment run immediately above each approved step.
let approvedSteps header (text: string) =
    let lines = text.Split('\n')
    let isComment (line: string) = line.TrimStart().StartsWith("#")
    blocksWhere ((=) header) text
    |> Array.map (fun (start, step) ->
        let comment = lines[.. start - 1] |> Array.rev |> Array.takeWhile isComment |> Array.rev
        String.concat "\n" comment, step)
let sdkInstallers = approvedSteps "- task: UseDotNet@2"
let pinsSdkOutsideGlobalJson (step: string) =
    step.Contains("includePreviewVersions: true")
    || step.Split('\n') |> Array.exists (fun line -> line.TrimStart().StartsWith("version:"))

let approvedTemplates (text: string) =
    text.Contains("repository: 1esPipelines\n    type: git")
    && text.Contains("name: 1ESPipelineTemplates/1ESPipelineTemplates")
    && text.Contains("ref: refs/tags/release")
let nestedStages (text: string) =
    text.Contains("extends:\n  template:") && text.Contains("\n  parameters:\n")
    && text.Contains("\n    stages:\n") && not (text.Contains("\nstages:"))
let trustedConditions =
    [ "and(succeeded(),"; "eq(variables['Build.Repository.Name'], 'Azure/DatatypeChannels.ASB')"
      "in(variables['Build.Reason'], 'IndividualCI', 'BatchedCI', 'Manual')"
      "eq(variables['Build.SourceBranch'], 'refs/heads/master')" ]
let manualConditions =
    [ "and(succeeded(),"; "eq(variables['Build.Repository.Name'], 'Azure/DatatypeChannels.ASB')"
      "eq(variables['Build.Reason'], 'Manual')"; "eq(variables['Build.SourceBranch'], 'refs/heads/master')" ]
let hasCondition terms stage =
    let condition = single "condition: >-" stage
    condition <> "" && terms |> List.forall (fun (term: string) -> condition.Contains term)

// ---- Preview: trusted avs-oss build, integration and preview-feed publication ----
let previewBuildStage = single "- stage: build" previewYaml
let previewBuildJob = single "- job: build" previewBuildStage
let previewIntegrationStage = single "- stage: integration" previewYaml
let previewIntegrationJob = single "- job: integration" previewIntegrationStage

check "preview definition exists" (previewYaml.Length > 0)
// promote-fetch requires these timeline records; renaming them in YAML must fail here.
let yamlNames (key: string) (text: string) =
    [ for found in Regex.Matches(text, $@"(?m)^\s*- {key}: (\S+)\s*$") -> found.Groups[1].Value ]
let stepsNamed (displayName: string) (text: string) =
    blocksWhere isStep text |> Array.map snd |> Array.filter (shape >> List.contains $"displayName: {displayName}")
check "preview stages are exactly the build and integration stages promotion requires"
    (yamlNames "stage" previewYaml = [ BuildStage; IntegrationStage ])
check "preview integration stage has exactly the job promotion requires"
    (yamlNames "job" previewIntegrationStage = [ IntegrationJob ]
     && integrationJobIdentifier = $"{IntegrationStage}.{IntegrationJob}.__default")
for displayName, target in [ IntegrationTask, "preview-integration"; PublishTask, "preview-publish" ] do
    check $"preview has exactly one '{displayName}' step, in the integration job, running {target}"
        (stepsNamed displayName previewYaml |> Array.length = 1
         && stepsNamed displayName previewIntegrationJob
            |> Array.exists (fun step -> step.Contains($"dotnet fsi build.fsx -t {target}"))
         && occurrences displayName previewYaml = 1)
check "preview extends the 1ES Official template"
    (previewYaml.Contains("extends:\n  template: v1/1ES.Official.PipelineTemplate.yml@1esPipelines\n  parameters:\n"))
check "preview uses the approved 1ES template repository" (approvedTemplates previewYaml)
check "preview stages are nested under extends parameters" (nestedStages previewYaml)
check "preview triggers batched master only, never tags"
    (shape (single "trigger:" previewYaml) = ["trigger:"; "batch: true"; "branches:"; "include:"; "- master"]
     && not ((single "trigger:" previewYaml).Contains("tags")))
check "preview definition disables PRs" (previewYaml.Contains("\npr: none\n"))
check "preview builds on the ARM64 Azure Linux pool"
    (shape (single "pool:" previewYaml) =
        [ "pool:"; "name: avs-management-1es-arm64-pool-westus2"
          "image: avs-management-azure-linux-3-arm64-1es-image-westus2"; "os: linux"; "hostArchitecture: Arm64" ])
check "preview source analysis stays on Windows"
    (shape (single "sourceAnalysisPool:" previewYaml) =
        [ "sourceAnalysisPool:"; "name: avs-management-1es-hosted-pool"
          "image: avs-management-windows-2025-1es-image"; "os: windows" ])
for name, stage in [ "build", previewBuildStage; "integration", previewIntegrationStage ] do
    check $"preview {name} stage requires trusted repository, reason and master" (hasCondition trustedConditions stage)
check "Scripting Metadata appears only in the preview integration job"
    (occurrences "azureSubscription: Scripting Metadata" previewIntegrationJob = 2
     && occurrences "Scripting Metadata" combinedYaml = occurrences "Scripting Metadata" previewIntegrationJob)
let feedVariable =
    "PREVIEW_FEED: https://pkgs.dev.azure.com/avs-oss/Public/_packaging/OSS-FSharp-Preview/nuget/v3/index.json"
check "preview feed URL is defined once, as the PREVIEW_FEED variable"
    (occurrences "pkgs.dev.azure.com" combinedYaml = 1
     && single "variables:" previewYaml |> hasLines [ "PACKAGE_PATCH_OFFSET: '0'"; feedVariable ])
check "preview feed variable passes build.fsx feed validation"
    (let url = feedVariable.Substring("PREVIEW_FEED: ".Length) in previewFeed url = url)
check "preview invokes exactly preview, check-trust, preview-integration and preview-publish"
    (fsiTargets previewYaml = [ "preview"; "check-trust"; "preview-integration"; "preview-publish" ])
check "preview build maps the drop and external check directory"
    (single "- script: dotnet fsi build.fsx -t preview" previewBuildJob
     |> hasLines [ "ARTIFACT_DIRECTORY: $(Build.ArtifactStagingDirectory)/drop"
                   "CHECK_DIRECTORY: $(Agent.TempDirectory)/pipeline-contracts" ])
check "preview build publishes the governed drop artifact"
    (single "- output: pipelineArtifact" previewBuildJob
     |> hasLines [ "targetPath: $(Build.ArtifactStagingDirectory)/drop"; "artifactName: drop" ])
check "preview build checks out without persisted credentials"
    (single "- checkout: self" previewBuildJob |> hasLines [ "persistCredentials: false" ])
check "preview integration consumes the same-run drop"
    (single "- input: pipelineArtifact" previewIntegrationJob
     |> hasLines [ "artifactName: drop"; "targetPath: $(Pipeline.Workspace)/drop" ])
check "preview integration checks out full history without persisted credentials"
    (single "- checkout: self" previewIntegrationJob |> hasLines [ "fetchDepth: 0"; "persistCredentials: false" ])
let azureLogins = blocks "- task: AzureCLI@2" previewIntegrationJob
check "preview Azure logins use Scripting Metadata without exporting credentials"
    (azureLogins.Length = 2
     && azureLogins |> Array.forall (hasLines [ "azureSubscription: Scripting Metadata"; "addSpnToEnvironment: false"
                                                "useGlobalConfig: false"; "visibleAzLogin: false" ]))
check "preview verifies master ancestry before any Azure login"
    (inOrder [ "dotnet fsi build.fsx -t check-trust"; "- task: AzureCLI@2" ] previewIntegrationJob)
let cliApproved =
    match approvedSteps "- script: sudo dnf install -y azure-cli" previewYaml with
    | [| comment, _ |] -> comment.Contains("WARNING: Runtime package install")
    | _ -> false
check "Azure CLI install carries the owner approval warning and runs only in integration"
    (cliApproved && occurrences "dnf install" combinedYaml = 1
     && inOrder [ "sudo dnf install -y azure-cli"; "- task: AzureCLI@2" ] previewIntegrationJob)
let integrationLogin = azureLogins |> Array.tryFind (fun step -> step.Contains("-t preview-integration")) |> Option.defaultValue ""
// DefaultAzureCredential would try the 1ES agent's managed identity (another tenant) before the CLI login.
check "preview integration tests the drop against the Entra-only namespace with the CLI-only credential"
    (integrationLogin |> hasLines [ "ARTIFACT_DIRECTORY: $(Pipeline.Workspace)/drop"
                                    "SERVICE_BUS_NAMESPACE: datatype-channels-ci.servicebus.windows.net"
                                    "AZURE_TOKEN_CREDENTIALS: AzureCliCredential" ]
     && namespaceFqdn "datatype-channels-ci.servicebus.windows.net" <> "")
let testResults = single "- task: PublishTestResults@2" previewIntegrationJob
check "preview publishes strict TRX results from the drop"
    (testResults |> hasLines [ "condition: succeededOrFailed()"; "testResultsFormat: VSTest"
                               "testResultsFiles: '$(Pipeline.Workspace)/drop/results/*.trx'"
                               "failTaskOnFailedTests: true"; "failTaskOnMissingResultsFile: true" ])
let publishLogin = azureLogins |> Array.tryFind (fun step -> step.Contains("-t preview-publish")) |> Option.defaultValue ""
check "preview publication runs only after integration results"
    (testResults <> "" && publishLogin <> ""
     && inOrder [ "-t preview-integration"; "- task: PublishTestResults@2"; "-t preview-publish" ] previewIntegrationJob)
check "preview feed token is masked and exported before build.fsx reads it"
    (inOrder [ "set -eu"; "PREVIEW_FEED_TOKEN=\"$(az account get-access-token"; "##vso[task.setsecret]$PREVIEW_FEED_TOKEN"
               "export PREVIEW_FEED_TOKEN"; "dotnet fsi build.fsx -t preview-publish" ] publishLogin
     && publishLogin |> hasLines [ "ARTIFACT_DIRECTORY: $(Pipeline.Workspace)/drop"; "PREVIEW_FEED: $(PREVIEW_FEED)" ])
for token in [ "onebranch.pipeline.signing"; "publishFeedCredentials"; "ADO-AVS-OSS-Access"; "- output: nuget"; "environment:" ] do
    check $"preview definition has no {token}" (previewYaml.Length > 0 && not (previewYaml.Contains token))

// ---- Promotion: msazure OneBranch, sign and release one tested preview ----
let buildStage = single "- stage: build" official
let buildJob = single "- job: build" buildStage
let release = single "- stage: release" official

check "promotion definition exists" (official.Length > 0)
check "promotion extends the OneBranch governed cross-platform template"
    (official.Contains("extends:\n  template: v2/OneBranch.Official.CrossPlat.yml@templates\n  parameters:\n")
     && official.Contains("- repository: templates\n    type: git\n    name: OneBranch.Pipelines/GovernedTemplates\n"))
check "promotion stages are nested under extends parameters" (nestedStages official)
check "promotion declares the NonAzure release category"
    (official.Contains("\n  parameters:\n    release:\n      category: NonAzure\n"))
check "promotion does not reuse the PR build stage" (not (official.Contains("build.yml@self")))
check "promotion is manual only" (official.Contains("\ntrigger: none\n") && official.Contains("\npr: none\n"))
// Azure DevOps expands the YAML without parameters for the Triggers page; promote-fetch rejects 0.
check "promotion takes a numeric preview run ID defaulting to unset 0"
    (single "- name: previewRunId" official |> hasLines [ "type: number"; "default: 0" ])
check "promotion has no publishPackage switch" (official.Length > 0 && not (official.Contains("publishPackage")))
check "promotion build stage requires a manual master run" (hasCondition manualConditions buildStage)
check "promotion build job runs on the OneBranch Windows pool"
    (shape (single "pool:" buildJob) = ["pool:"; "type: windows"])
let binarySigning, packageSigning =
    match blocks "- task: onebranch.pipeline.signing@1" buildJob with
    | [| binaries; package |] -> binaries, package
    | _ -> "", ""
// The internal_azure_service profile is the silent fallback for a misspelled signing profile.
check "promotion has exactly two OneBranch signing tasks, both in the build job"
    (binarySigning <> "" && occurrences "onebranch.pipeline.signing@" combinedYaml = 2
     && pipelineFiles |> Array.forall (fun text -> not (text.Contains("internal_azure_service"))))
check "DLL signing uses the external_distribution profile on isolated first-party inputs"
    (binarySigning |> hasLines
        [ "command: sign"; "signing_profile: external_distribution"; "files_to_sign: '*.dll'"
          @"search_root: $(Build.SourcesDirectory)\out\drop.signing" ])
check "NuGet signing uses CP-401405 on the repacked NuGet directory only"
    (packageSigning |> hasLines
        [ "command: sign"; "cp_code: CP-401405"; "files_to_sign: '*.nupkg'"
          @"search_root: $(Build.SourcesDirectory)\out\drop\nuget" ])
check "promotion signs between fetch, pack and stage"
    (binarySigning <> ""
     && inOrder [ "dotnet fsi build.fsx -t promote-fetch"; binarySigning
                  "dotnet fsi build.fsx -t promote-pack"; packageSigning
                  "dotnet fsi build.fsx -t promote-stage" ] buildJob)
check "promotion invokes only promotion and publication targets"
    (fsiTargets official = [ "promote-fetch"; "promote-pack"; "promote-stage"; "publish" ])
for token in [ "dotnet build"; "dotnet pack"; "dotnet test"; "dotnet restore"; "dotnet publish"; "vstest"
               "build.fsx -t ci"; "build.fsx -t preview"; "build.fsx -t check"; "integration"
               "CHECK_DIRECTORY"; "SERVICE_BUS_NAMESPACE"; "continueOnError:" ] do
    check $"promotion never builds, retests or tolerates failure via {token}" (not (official.Contains token))
// build.fsx signs ARTIFACT_DIRECTORY + ".signing", keeps the preview in ARTIFACT_DIRECTORY + ".preview"
// and repacks into ARTIFACT_DIRECTORY\nuget.
check "signing roots derive from the promotion artifact directory"
    (buildJob |> hasLines [ @"ob_outputDirectory: $(Build.SourcesDirectory)\out\drop" ]
     && fsiSteps buildJob |> Array.length = 3
     && fsiSteps buildJob |> Array.forall (hasLines [ "ARTIFACT_DIRECTORY: $(ob_outputDirectory)" ]))
let fetchStep = fsiSteps buildJob |> Array.tryFind (fun step -> step.Contains("-t promote-fetch")) |> Option.defaultValue ""
check "ADO-AVS-OSS-Access is used only to fetch the preview"
    (occurrences "ADO-AVS-OSS-Access" combinedYaml = 1 && occurrences "azureSubscription:" official = 1
     && fetchStep.TrimStart().StartsWith("- task: AzureCLI@2") && fetchStep.Contains("azureSubscription: ADO-AVS-OSS-Access"))
check "preview fetch masks the avs-oss token before build.fsx reads it"
    (inOrder [ "$env:AVS_OSS_TOKEN = az account get-access-token"; "##vso[task.setsecret]$env:AVS_OSS_TOKEN"
               "dotnet fsi build.fsx -t promote-fetch"; "exit $LASTEXITCODE" ] fetchStep
     && fetchStep |> hasLines [ "scriptType: ps"; "addSpnToEnvironment: false"; "useGlobalConfig: false"
                                "visibleAzLogin: false"; "PREVIEW_RUN_ID: ${{ parameters.previewRunId }}" ])

let stageIndents name =
    official.Split('\n') |> Array.filter (fun line -> line.TrimStart() = $"- stage: {name}") |> Array.map indent
// Rejecting the environment approval is the dry run; no template condition compiles release out.
check "release stage is unconditional, a sibling of build"
    (release <> "" && occurrences "- stage: release" official = 1
     && stageIndents "release" = stageIndents "build" && not (official.Contains("${{ if")))
check "release depends only on the promotion build" (release |> hasLines [ "dependsOn: build" ])
check "release requires a manual master run" (hasCondition manualConditions release)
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
check "release validates with the drop's own build.fsx"
    (fsiSteps release |> Array.exists (fun step ->
        step.Contains("-t publish")
        && hasLines [ @"workingDirectory: $(Pipeline.Workspace)\drop"; @"ARTIFACT_DIRECTORY: $(Pipeline.Workspace)\drop"
                      "RELEASE_REQUESTED: 'true'" ] step))
check "INTEGRATION_SUCCEEDED is retired" (not (combinedYaml.Contains("INTEGRATION_SUCCEEDED")))
let push = single "- task: DotNetCoreCLI@2" release
check "governed push follows artifact validation"
    (push <> "" && inOrder [ "dotnet fsi build.fsx -t publish"; push ] release)
check "governed push uses only the validated package folder and external NuGet connection"
    (push |> hasLines
        [ "command: push"; "nuGetFeedType: external"; "publishFeedCredentials: DatatypeChannels-ASB-NuGetOrg"
          @"packagesToPush: $(Pipeline.Workspace)\drop\nuget\*.nupkg" ])
check "release credentials belong only to the governed task"
    (occurrences "publishFeedCredentials:" combinedYaml = 1 && push.Contains("publishFeedCredentials:"))
check "promotion scripts run on Windows PowerShell"
    (fsiSteps official |> Array.length = 4
     && fsiSteps official |> Array.forall (fun step ->
        step.TrimStart().StartsWith("- powershell: |")
        || (step.TrimStart().StartsWith("- task: AzureCLI@2") && hasLines [ "scriptType: ps" ] step))
     && not (official.Contains("- script:") || official.Contains("- bash:"))
     && pipelineFiles |> Array.forall (fun text -> not (text.Contains("pwsh") || text.Contains("scriptType: pscore"))))

// ---- All definitions ----
for token in [ "EsrpCodeSigning"; "NuGetAuthenticate@"; "ESRP_" ] do
    check $"no pipeline file references {token}"
        (pipelineFiles.Length > 0 && pipelineFiles |> Array.forall (fun text -> not (text.Contains token)))
for token in [ "nuget push"; "--api-key"; "NUGET_API_KEY"; "NUGET_REPO_KEY"; "ClearTextPassword"
               "allowPackageConflicts"; "--skip-duplicate" ] do
    check $"no raw or conflict-tolerant publication in YAML via {token}"
        (not (combinedYaml.Contains(token, StringComparison.OrdinalIgnoreCase)))
for name, text in
    [ "PR shared build", buildYaml; "preview build", previewBuildJob; "preview integration", previewIntegrationJob
      "promotion build", buildJob; "release", release ] do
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
    (allSdkInstallers.Length = 5
     && allSdkInstallers.Length = occurrences "UseDotNet@" combinedYaml
     && allSdkInstallers |> Array.forall (snd >> pinsSdkOutsideGlobalJson >> not))
check "UseDotNet@2 and the approved Azure CLI package are the only tool installers"
    (allSdkInstallers.Length = 5 && occurrences "dnf install" combinedYaml = 1
     && not ([ "NuGetToolInstaller@"; "UsePythonVersion@"; "UseNode@"; "NodeTool@"; "apt-get"; "yum "
               "curl "; "wget "; "Invoke-WebRequest"; "dotnet-install" ]
             |> List.exists (fun installer -> combinedYaml.Contains installer)))

// ---- PR validation (unchanged) ----
check "unofficial PR template"
    (prYaml.Contains("template: v1/1ES.Unofficial.PipelineTemplate.yml@1esPipelines"))
check "PR approved template repository" (approvedTemplates prYaml)
check "PR stages are nested under extends parameters" (nestedStages prYaml)
check "PR shares only build stage" (prYaml.Contains("- template: /.pipelines/build.yml@self"))
let sourceAnalysisPool =
    [ "sourceAnalysisPool:"; "name: $(PR_SOURCE_ANALYSIS_POOL_NAME)"
      "image: $(PR_SOURCE_ANALYSIS_POOL_IMAGE)"; "os: windows" ]
check "PR builds on the Linux pool; source analysis stays on Windows"
    (shape (single "pool:" prYaml) = ["pool:"; "name: $(PR_POOL_NAME)"; "image: $(PR_POOL_IMAGE)"; "os: linux"]
     && shape (single "sourceAnalysisPool:" prYaml) = sourceAnalysisPool)
for name, text in ["promotion", official; "PR", prYaml] do
    check $"{name} no copied Management resources"
        (text.Length > 0 && not (text.Contains("avs-management-") || text.Contains("Scripting Metadata")))

check "PR has no CI trigger" (prYaml.Contains("\ntrigger: none\n"))
check "PR targets master and skips drafts"
    (prYaml.Contains("\npr:\n  autoCancel: true\n  drafts: false\n  branches:\n    include:\n    - master"))
for forbidden in
    [ "AzureCLI@"; "azureSubscription:"; "NUGET_REPO_KEY"; "publishFeedCredentials:"; "- group:"; "environment:"
      "publishPackage"; "TRUSTED_"; "NuGetAuthenticate@"; "onebranch.pipeline.signing"
      "stage: integration"; "stage: release"; "PREVIEW_FEED"; "promote-"; "-t preview"
      "Scripting Metadata"; "ADO-AVS-OSS-Access" ] do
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
     && fsiTargets buildYaml = [ "ci" ] && not (buildYaml.Contains("dotnet fsi tests/")))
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

// ---- build.fsx source contracts ----
let buildSource = readText "build.fsx"
check "CI restore explicitly consumes repository config"
    (buildSource.Contains("""["restore"; Pipeline.solution; "--configfile"; Pipeline.nugetConfig]"""))
check "every pack forbids rebuild and restore"
    (buildSource.Contains("""[ "pack"; libraryProject; "-c"; "Release"; "--no-build"; "--no-restore"; "--output"; packages ]"""))
check "preview changes only the package version, never the assembly version"
    (buildSource.Contains("""Pipeline.packLibrary [ $"-p:PackageVersion={packageVersion}" ]"""))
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
for token in [ "ESRP"; "requireConfiguration"; "NUGET_PUBLISH_SERVICE_CONNECTION"; "1ES.PublishNuGet"
               "INTEGRATION_SUCCEEDED"; "NUGET_REPO_KEY"; "NUGET_API_KEY" ] do
    check $"build.fsx no longer references {token}" (not (buildSource.Contains token))
check "local FAKE restore explicitly consumes repository config"
    (buildSource.Contains("ConfigFile = Some Pipeline.nugetConfig"))
check "no pipeline source override or FSI feed injection"
    (not (buildSource.Contains("NUGET_RESTORE_SOURCE") || combinedYaml.Contains("NUGET_RESTORE_SOURCE")
          || buildSource.Contains("\"--source\"; source") || buildSource.Contains("#i \"nuget:")))
check "the only push is the preview push through the temporary config"
    (occurrences "\"nuget\"; \"push\"" buildSource = 1
     && buildSource.Contains("""dotnet root [ "nuget"; "push"; package; "--source"; "preview"; "--api-key"; "az"; "--configfile"; config ]"""))
printfn "%d checks passed" count
