# Revit Test Runner

> **Unofficial .NET 10 port.** This branch, `net10`, belongs to a fork of
> [kristoffer-tungland/RevitTestRunner](https://github.com/kristoffer-tungland/RevitTestRunner). It holds the
> upstream code and the upstream pull request 20, which is not merged, built for .NET 10 for Revit 2025, 2026 and
> 2027. It fixes six defects of the upstream code and repairs what the pull request breaks. It runs tests on
> .NET 10 against a stand-in for Revit, but **it has not been run inside Revit**. Its packages are not on
> nuget.org: you build them from this branch.

## The .NET 10 port

Branch `main` of this fork is the upstream code, unchanged, at commit `0512a85` of 2025-08-07. Branch `net10` is
one commit on top of it. That commit holds:

- [pull request 20](https://github.com/kristoffer-tungland/RevitTestRunner/pull/20) of the upstream repository,
  which is open and not merged, as it is at its commit `1c28104`. It is the work of the upstream author;
- the move to .NET 10 for the three Revit years;
- the repairs of what the pull request breaks;
- the fixes of six defects of the upstream code.

### What the port changes

- Every project that targeted `net8.0` targets `net10.0-windows7.0`, for the three Revit years. The pull request
  chooses the framework from the Revit year: .NET 10 for 2027, .NET 8 for 2025 and 2026. The port sets .NET 10 for
  the three years, because it is made for the Revit releases that run on .NET 10. `RevitDebuggerHelper` stays on
  .NET Framework 4.8.
- The Revit year is 2025 by default, as in the upstream code: the port is made first for Revit 2025.5. Pass
  `-p:RevitVersion=2026` or `-p:RevitVersion=2027` for the other years.
- The package version is `<Revit year>.10.0`, for example `2025.10.0`. It is higher than the upstream `2025.1.0`,
  so a reference written `Version="2025.*"` takes the port when both are among the package sources. The pull
  request sets a pre-release version, `<Revit year>.1.1-pullrequest0020.10`: the port does not take it.
- The build output folders and the folders inside the package are named `net10.0-windows7.0`.
- The description of the package says that the build is unofficial, and its project and repository links point to
  this fork.

### What the pull request 20 brings

- **A pre-release package can be installed as a Revit add-in.** This is its purpose. A package version such as
  `2025.1.1-pullrequest0020.10` becomes the four-part version `2025.1.1.2010` in the name of the add-in manifest,
  in the name of the add-in folder and in the name of the pipe. A release version gets a fourth part too: the
  add-in of the package `2025.10.0` is installed as `RevitAddin.Xunit.2025.10.0.0.addin`.
- **The tool that installs the add-in comes with the adapter.** `RevitTestFramework.Common.exe` is in
  `build\net10.0-windows7.0` of the package and is copied to the output folder of the test project, where the
  adapter finds it.
- **The Revit API can come from an installed Revit.** The build takes `RevitAPI.dll` and `RevitAPIUI.dll` from
  `C:\Program Files\Autodesk\Revit <year>` when they are there, and from the Nice3point packages otherwise.
- **The folder of Revit comes from the registry.** To start Revit, the adapter reads the folder where Revit is
  installed under `HKLM\SOFTWARE\Autodesk\Revit\<year>`. When the registry names no folder that holds `Revit.exe`,
  it uses `C:\Program Files\Autodesk\Revit <year>`, as before.
- **`{RevitInstallPath}` in a local path** is replaced by that folder, as in
  `[RevitFact(localPath: @"{RevitInstallPath}\Samples\sample.rvt")]`. A path under
  `C:\Program Files\Autodesk\Revit <year>` whose file does not exist is also tried under the folder that the
  registry names.
- **A cloud test that keeps the sample GUIDs is skipped**, with a message that says to replace them. A sample GUID
  holds only the letters A and B, as in `MyRevitTestsXunit/CloudModelTests.cs`. That sample failed before: its
  GUIDs are not valid.
- **Unit tests for the handling of versions**, in the new project `RevitTestFramework.Common.Tests`.
- **A sample project that takes the adapter from a package source**, `MyRevitTestsNuGet`.
- `run-local-tests.ps1` and `test-multi-version-build.ps1` also name Revit 2027.

### What the port does not take from the pull request

- **Its changes to the two GitHub workflows.** The workflow files are those of `main`.
- **Five built files that it commits in `RevitAddin.Xunit/`**: the installation tool and the contracts assembly. A
  build produces them.
- **The package source that it adds to `nuget.config`**, the GitHub Packages feed of its author. That feed answers
  only to an authenticated account: with it, the restore of the solution of the pull request failed here.
- **`MyRevitTestsNuGet` in the solution.** The solution of the pull request lists that project twice, which
  `dotnet sln` refuses, and the project takes its package from the feed above. Its folder is in the tree, but the
  solution does not name it.
- **Its change to the test runner for the timeout.** It cancels, at the timeout, the token of a test that takes
  one. The sixth fix below does that and also fails a test that takes no token, so the port keeps its own code.
- Its framework for Revit 2025 and 2026 and its version number, as said above.

### What the port repairs in the pull request

- **The cancel pipe, the debugger and the cleanup.** The first commit of the pull request rewrites
  `PipeClientHelper.cs`. In that rewrite, the method that sends a run to Revit no longer opens the pipe through
  which Revit learns that a run is canceled, no longer attaches the Visual Studio debugger to Revit nor detaches
  it, and no longer closes, at the end of the run, the Revit that the adapter started. The port puts the code of
  `main` back for the three, after the connection code of the pull request.
- **A release version built from a git checkout.** The .NET SDK adds the commit to the version of an assembly, as
  in `2025.10.0+<commit>`. The pull request removes it from a pre-release version only. With a release version,
  the manifest was named `RevitAddin.Xunit.2025.10.0+<commit>.0.addin`, the adapter looked for
  `RevitAddin.Xunit.2025.10.0.0.addin`, and no test ran. The commit is now removed from every version, and two
  cases are added to the unit tests.
- **The output folder of a debug build.** A debug build of the adapter looked for the installation tool in the
  `net8.0` output folder of the add-in, a folder that no build of the pull request writes. It now looks in
  `net10.0-windows7.0`.

### What the port fixes in the upstream code

The six defects below are in the code of `main`. The pull request keeps the first five and fixes the sixth for the
tests that take a `CancellationToken`. They do not come from the move to .NET 10: the sources of `main` built for
.NET 8 show them too.

- **A run stopped after its first test** when the main thread of Revit has no synchronization context. `RevitTask`
  held one request at a time and cleared it once the request had completed. By then the next request could already
  be there, and it was lost. The requests now wait in a queue, and the code that awaits a request no longer goes on
  inside the external event.
- **A run that Revit did not finish could pass.** When Revit closed the connection before the end of a run, because
  it crashed or was closed, `dotnet test` counted the results received so far and ended with exit code 0 if none
  of them was a failure. The adapter now reports an error, so the run fails.
- **The result of a test could be lost.** The test runner and the loggers wrote to the pipe from several threads
  without a common lock. A long line, such as a failed test with its stack trace, could be cut in two, and the
  adapter dropped it: the failed test was missing from the results. All the writes now take the same lock.
- **An asynchronous test could block Revit.** The framework waited for the test with a plain wait on the main
  thread of Revit. When that thread has a synchronization context, the code after an `await` was posted to it and
  never ran: Revit stayed blocked. When it has none, that code ran on another thread, where the Revit API must not
  be called. The main thread now runs what the test posts while it waits, so the code after an `await` runs on the
  main thread. An `await` with `ConfigureAwait(false)` leaves it, as it says.
- **An `async void` test passed before it had ended.** The framework did not wait for it. A test that threw after
  an `await` was reported as passed, and its exception, which nothing caught, ended the process that hosts the
  tests. Such a test now runs to its end like the other asynchronous tests, and its exception fails it.
- **The `Timeout` of a `[RevitFact]` was not applied.** The token that a test receives was never canceled, and a
  test that lasted longer than its timeout passed. The token is now canceled when the timeout expires. A test that
  takes the `CancellationToken` is told so and decides how it ends. Any other test fails as timed out: the
  framework stops waiting for an asynchronous test, and a synchronous test, which nothing can stop, runs to its
  end first.

### What has been checked

| Check | Result |
|---|---|
| The solution builds for Revit 2025, 2026 and 2027 | Yes |
| The unit tests of `RevitTestFramework.Common.Tests`: the 25 of the pull request and the 2 added | 27 pass, for each of the three years |
| The package holds the files of the upstream package `2026.1.0`, in folders named for the new target, and the 4 files of the installation tool in `build\net10.0-windows7.0`: 41 files | Yes |
| A test project that references the package restores and builds, and `dotnet test --list-tests` lists its tests | Yes |
| The packages of the three years run a test project on .NET 10 against a stand-in for Revit: installation of the add-in, pipe connection, discovery, execution on the main thread, injection of `UIApplication`, `Document` and `CancellationToken`, results | Yes |
| The six fixes, against the same stand-in | Yes: see below |
| The registry, `{RevitInstallPath}` and the skipped cloud test, against the same stand-in and with a temporary registry key | Yes: see below |
| The cancel pipe, against the same stand-in | Yes: see below |
| Tests run inside Revit: the same steps with the real Revit API, opening of models, a Revit that the registry names | **Not tried** |
| The attachment of the Visual Studio debugger, and the closing of a Revit that the adapter started | **Not tried**: the machine of the checks has no Visual Studio and no Revit |
| A build that takes the Revit API from an installed Revit | **Not tried**, for the same reason |
| `MyRevitTestsNuGet` and the two PowerShell scripts | Not tried |
| The GitHub workflows | Not adapted: they are those of `main` (.NET 8 SDK, Revit 2025 and 2026) and have not run on this branch |

The stand-in is a process named `Revit.exe` that runs on .NET 10. It loads the add-in from the Revit add-ins folder
and runs the external events on its main thread. Its `RevitAPI` and `RevitAPIUI` assemblies hold only the members
that the framework calls. It is not Revit and it is not in this repository: it shows that the framework works on
.NET 10, and nothing about the Revit API itself.

The checks of the fixes used four test projects:

- 11 tests, 9 that pass and 2 that fail on purpose;
- 7 asynchronous tests, 6 that pass and 1 that throws after an `await`;
- 2 tests, one of them an `async void` test that throws after an `await`;
- 8 tests for the timeout, 6 that must pass and 2 that last longer than their timeout. Four of them are upstream
  samples, unchanged: the three of `MyRevitTestsXunit/CancellationTokenTests.cs` on `main`, and the one that the
  pull request puts in the place of one of them. One test has no timeout.

The column "Without the fixes" is the code of `main` built for .NET 10, measured before the port took the pull
request. The column "This branch" counts the runs made for the three years with the packages of this branch. The
runs of the last three cases are half with and half without a synchronization context on the main thread.

| Case | Without the fixes | This branch |
|---|---|---|
| The 11 tests, main thread without a synchronization context | The run stopped after the first test | 6 runs of 6 give the 11 results |
| The 11 tests, main thread with a synchronization context | 7 runs of 11 lost the result of a failed test | 9 runs of 9 give the 11 results |
| The process dies or stops during a run of 3 tests | The run passed, with exit code 0 | 12 runs of 12 fail, with an error that says that Revit closed the connection |
| A run whose tests all pass | Passed | 4 runs of 4 pass, with exit code 0 |
| The asynchronous tests | With a synchronization context, the process stayed blocked. Without one, the 4 tests that use the main thread after an `await` failed | 8 runs of 8 give the 7 results |
| The `async void` test | Reported as passed; its exception then ended the process | 8 runs of 8 report it as failed, with its exception |
| The tests for the timeout | Run without the sample of the pull request: 4 passed and 3 failed in 47 seconds. The token was never canceled, the asynchronous test without a token passed after 20 seconds, and two upstream samples failed with their own message that the timeout did not work | 8 runs of 8 in 9 seconds: the 6 tests pass and the 2 others fail as timed out |

The package that the pull request itself builds was run against the same stand-in too, as it is at `1c28104`, for
Revit 2027, its only year on .NET 10:

- with a synchronization context, the run of the 11 tests gave 10 results: the result of a failed test was lost;
- without one, the run stopped after the first test. When the stand-in was then stopped, the run passed, with
  exit code 0 and one test;
- in these two runs and in the run for the cancel pipe below, the add-in reported that it could not connect to the
  cancel pipe.

The check of the cancel pipe runs one test of 8 seconds with a test session timeout of 4 seconds, so that the test
platform ends the test host during the test. With the packages of this branch, in 3 runs of 3, one for each year,
the add-in connected to the cancel pipe and received the cancellation request. The test that was running was not
told: the upstream code cancels a run between two tests.

The checks of the registry, of `{RevitInstallPath}` and of the cloud tests used a project of 5 tests, run 8 times
with the packages of this branch: for the three years, half with and half without a synchronization context. The
stand-in opens no model, so a test that asks for a model and is not skipped fails there, and its message names the
model that it asked for. The machine of the checks has no Revit, so its registry names no folder.

| Case | On `main` | This branch |
|---|---|---|
| A cloud test with the GUIDs of the upstream sample | Failed: "Invalid project GUID format" | Skipped, with the message that says to replace them |
| A cloud test with other GUIDs | Not skipped | Not skipped |
| A test that its attribute skips | Skipped | Skipped |
| A local path with `{RevitInstallPath}` | The token stayed in the path | The path is under `C:\Program Files\Autodesk\Revit <year>` |
| The adapter finds no running Revit | It looks for `C:\Program Files\Autodesk\Revit <year>\Revit.exe` | The same |

The two readings of the registry, the one of the adapter and the one of the framework, were also called directly,
in a process where a temporary key took the place of `HKEY_LOCAL_MACHINE`. The 10 results of 10 are as expected:
without a key, with a key whose folder holds `Revit.exe`, with a key whose folder does not, with a key under
`WOW6432Node` only, and next to a key that is not a product key.

The add-in is loaded into the Revit process, so it needs a Revit release that runs on .NET 10. A process that runs
on .NET 8 refuses to load it. For a Revit that runs on .NET 8, use the upstream packages.

### Build the packages

With the .NET 10 SDK on Windows:

```
dotnet build RevitTestRunner.sln -c Release
dotnet pack RevitXunitAdapter/RevitXunitAdapter.csproj -c Release --no-build -o packages
```

These two commands give the package for Revit 2025. Add `-p:RevitVersion=2026` or `-p:RevitVersion=2027` to both
for another year.

Build first, then pack with `--no-build`: the package takes the files of the add-in from the build output, and it
only finds them when they exist before the pack starts. A pack on a tree that was never built reports no error and
gives a package of 19 files instead of 41.

The unit tests run without Revit:

```
dotnet test RevitTestFramework.Common.Tests/RevitTestFramework.Common.Tests.csproj -c Release
```

### Use the packages in a test project

Declare the folder of the packages as a source, in a `nuget.config` next to the test project:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="revitxunit-net10" value="C:\path\to\packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
```

Then target `net10.0-windows` in the test project:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
    <RevitVersion>2025</RevitVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.12.0" />
    <PackageReference Include="RevitXunit.TestAdapter" Version="$(RevitVersion).*" />
    <PackageReference Include="Nice3point.Revit.Api.RevitAPI" Version="$(RevitVersion).*" />
    <PackageReference Include="Nice3point.Revit.Api.RevitAPIUI" Version="$(RevitVersion).*" />
  </ItemGroup>
</Project>
```

### License

MIT, like the upstream project. The [LICENSE](./LICENSE) file is the upstream one.

---

The rest of this page is the upstream README, with one line added for `{RevitInstallPath}`. Its badges, its
package links and its .NET 8 instructions describe the upstream project.

[![Build and Publish](https://github.com/kristoffer-tungland/RevitTestRunner/actions/workflows/build-and-publish.yml/badge.svg)](https://github.com/kristoffer-tungland/RevitTestRunner/actions/workflows/build-and-publish.yml)
[![PR Validation](https://github.com/kristoffer-tungland/RevitTestRunner/actions/workflows/pr-validation.yml/badge.svg)](https://github.com/kristoffer-tungland/RevitTestRunner/actions/workflows/pr-validation.yml)
[![NuGet](https://img.shields.io/nuget/v/RevitXunit.TestAdapter.svg?logo=nuget&label=NuGet)](https://www.nuget.org/packages/RevitXunit.TestAdapter/)
[![NuGet Downloads](https://img.shields.io/nuget/dt/RevitXunit.TestAdapter.svg?logo=nuget&label=Total%20Downloads)](https://www.nuget.org/packages/RevitXunit.TestAdapter/)

## Supported Revit Versions

| Revit Version | NuGet Package | Status |
|---------------|---------------|--------|
| 2025 | [![NuGet](https://img.shields.io/badge/nuget-2025.1.0-blue?logo=nuget)](https://www.nuget.org/packages/RevitXunit.TestAdapter/2025.1.0) | ✓ Supported |
| 2026 | [![NuGet](https://img.shields.io/badge/nuget-2026.1.0-green?logo=nuget)](https://www.nuget.org/packages/RevitXunit.TestAdapter/2026.1.0) | ✓ Supported |


**RevitXunit.TestAdapter** is a powerful xUnit test adapter that enables seamless integration testing of Autodesk Revit add-ins directly within the Revit environment. Write standard xUnit tests that automatically load Revit models, access the full Revit API, and execute inside a running Revit instance while reporting results back to Visual Studio Test Explorer or your CI/CD pipeline. Perfect for BIM developers who need reliable, automated testing of Revit functionality without the complexity of manual testing workflows.

---

## Table of Contents
- [Projects](#projects)
- [Key Features](#key-features)
- [Getting Started](#getting-started)
- [Quick Example](#quick-example)
- [What Can You Do?](#what-can-you-do)
- [Full Attribute Reference](#full-attribute-reference)
- [Local Path Support and Special Folders](#local-path-support-and-special-folders)
- [Test Output Logs](#test-output-logs)
- [Example: Worksharing Test](#example-worksharing-test)
- [Advanced](#advanced)
- [Requirements](#requirements)
- [How It Works](#how-it-works)
- [Example tests](#example-tests)

---

## Projects

- **RevitAddin.Xunit** – Add-in loaded into Revit. Implements xUnit runner and a named pipe server.
- **RevitAdapterCommon** – Shared helper library for connecting the adapters to the Revit pipe.
- **RevitXunitAdapter** – Test adapter for xUnit. Discovers tests and sends execution commands to the Revit process.
- **RevitTestFramework.Xunit** – xUnit-specific framework components and runners.
- **RevitTestFramework.Xunit.Contracts** – Attributes and helpers shared by the add-in and test projects.
- **RevitDebuggerHelper** – .NET Framework 4.8 helper for Visual Studio debugger operations with advanced multi-instance support.
- **MyRevitTestsXunit** – Example xUnit test library that uses the `RevitFact` attribute.

---

## Key Features

- **🔧 Standard xUnit Tests** - Write familiar xUnit tests with `[RevitFact]` attribute
- **📁 Automatic Model Loading** - Load local files, cloud models, or use active documents
- **🔌 Full Revit API Access** - Tests run inside Revit with complete API access
- **🔍 Visual Studio Integration** - Results appear in Test Explorer with intelligent debugger support
- **🚀 CI/CD Ready** - Works with dotnet test and build pipelines
- **📝 Version Placeholders** - Dynamic Revit version path resolution
- **🎯 Multiple Parameter Types** - Inject Document, UIApplication, or both
- **🐛 Advanced Debugging** - Smart Visual Studio instance detection for seamless debugging experience
- **🏗️ Worksharing Support** - Advanced workset and central model management with detailed logging

---

## Getting Started

### 1. Install the Test Adapter

To use the test framework, add the following NuGet package reference to your test project:

```
<PackageReference Include="RevitXunit.TestAdapter" Version="$(RevitVersion).*" />
```

Or use this example test project file:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
    <RevitVersion>2025</RevitVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.8.0" />
    <PackageReference Include="RevitXunit.TestAdapter" Version="$(RevitVersion).*" />
  </ItemGroup>
  <ItemGroup>
    <PackageReference Include="Nice3point.Revit.Api.RevitAPI" Version="$(RevitVersion).*" />
    <PackageReference Include="Nice3point.Revit.Api.RevitAPIUI" Version="$(RevitVersion).*" />
  </ItemGroup>
</Project>
```

---

## Quick Example

```csharp
using Xunit;
using RevitTestFramework.Xunit;
using Autodesk.Revit.DB;

public class MyRevitTests
{
    [RevitFact(@"C:\Models\sample.rvt")]
    public void Should_CountWalls(Document doc)
    {
        var walls = new FilteredElementCollector(doc)
            .WhereElementIsNotElementType()
            .OfClass(typeof(Wall))
            .ToElements();
        Assert.True(walls.Count > 0);
    }
}
```

---

## What Can You Do?

### 1. **Run xUnit Tests in Revit**
- Use `[RevitFact]` to run tests inside Revit.
- Inject `Document`, `UIApplication`, or both as parameters.

### 2. **Model Loading Options**
- **Active Document:**
  ```csharp
  [RevitFact]
  public void TestActiveDoc(Document? doc) { }
  ```
- **Local File:**
  ```csharp
  [RevitFact(@"C:\Models\sample.rvt")]
  public void TestLocalFile(Document doc) { }
  ```
- **Cloud Model:**
  ```csharp
  [RevitFact("project-guid", "model-guid")]
  public void TestCloudModel(Document doc) { }
  ```
- **Version Placeholder:**
  ```csharp
  [RevitFact(@"C:\Program Files\Autodesk\Revit {RevitVersion}\Samples\sample.rvt")]
  public void TestWithVersionPlaceholder(Document doc) { }
  ```

### 3. **Worksharing & Workset Management**
- **DetachOption:**
  - `DoNotDetach` (default)
  - `DetachAndPreserveWorksets`
  - `DetachAndDiscardWorksets`
  - `ClearTransmittedSaveAsNewCentral`
- **WorksetsToOpen:**
  - Open specific worksets by ID: `[RevitFact(@".\Project1.rvt", WorksetsToOpen = [1,2,5])]`
- **CloseModel:**
  - Close the model after test: `[RevitFact(CloseModel = true)]`

### 4. **Parameter Injection**
- `Document doc` or `Document? doc`
- `UIApplication uiapp`
- Both: `TestMethod(UIApplication uiapp, Document doc)`
- `CancellationToken cancellationToken`

### 5. **Cloud Region Support**
- Specify region: `[RevitFact(CloudRegion.EMEA, projectGuid: "...", modelGuid: "...")]`

### 6. **Advanced Debugging**
- Automatic debugger attach/detach to correct Visual Studio instance
- Environment variables:
  - `REVIT_DEBUG_DISABLE_AUTO_DETACH=true`
  - `REVIT_DEBUG_SYNC_DETACH=true`

### 7. **Comprehensive Logging**
- Log level set via `%LOCALAPPDATA%\RevitTestRunner\Logs\loglevel.txt`
- Levels: `Trace`, `Debug`, `Info`, `Warn`, `Error`, `Fatal`

---

## Full Attribute Reference

| Attribute/Parameter         | Description                                                      |
|----------------------------|------------------------------------------------------------------|
| `localPath`                | Path to local Revit file                                         |
| `projectGuid`, `modelGuid` | Cloud model GUIDs                                                |
| `CloudRegion`              | Cloud region (e.g., EMEA, US)                                    |
| `WorksetsToOpen`           | Array of workset IDs to open                                     |
| `DetachOption`             | How to detach from central (see above)                           |
| `CloseModel`               | Close model after test                                           |

---

## Local Path Support and Special Folders

You can specify the Revit file path in `[RevitFact]` using:

- **Absolute paths** (e.g. `C:\Models\sample.rvt`)
- **Relative paths** (e.g. `@".\Project1.rvt"`)
  - Relative paths are resolved from the test output directory (where your test assembly DLL is built)
- **Special folders**:
  - `%PROGRAMFILES%` (e.g. `%PROGRAMFILES%\Autodesk\Revit {RevitVersion}\Samples\sample.rvt`)
  - `%USERPROFILE%` (e.g. `%USERPROFILE%\Documents\Revit\MyModel.rvt`)
- **Version placeholders**:
  - `{RevitVersion}` is replaced with the actual Revit version at runtime
  - `{RevitInstallPath}` is replaced with the folder where Revit is installed, read from the registry

**Examples:**
```csharp
[RevitFact(localPath: @"%PROGRAMFILES%\Autodesk\Revit {RevitVersion}\Samples\Snowdon Towers Sample Architectural.rvt")]
public void TestSampleModel(Document doc) { }

[RevitFact(localPath: @".\Project1.rvt")]
public void TestRelativePath(Document doc) { }
```

---

## Test Output Logs

The test output logs provide detailed information about the test run and Revit environment. Key information includes:

- **Test Discovery and Execution:** Which tests were found, which models or cloud GUIDs are used, and which tests are being executed.
- **Add-in and Revit Instance Management:** Whether the Revit add-in was installed, which Revit process is used, and how the connection is established.
- **Model Loading:** The path, title, and type of the model being opened, DetachOption, WorksetsToOpen, and whether the model is workshared.
- **Workset Information:** IDs, names, open/closed status, and ownership of all worksets in the model. This is especially useful for configuring `WorksetsToOpen` in your tests.
- **Test Results:** Pass/fail status, execution time, and any errors or exceptions.
- **Cleanup:** Whether models or Revit processes are closed after the test run.

You can use the log output to debug test setup, extract workset IDs, and verify the test environment and results.

---

## Example: Worksharing Test

```csharp
[RevitFact(@".\Project1.rvt", WorksetsToOpen = [0], DetachOption = DetachOption.DetachAndPreserveWorksets, CloseModel = true)]
public void DetachAndPreserveWorksets_ShouldDetachModelAndPreserveWorksets(Document document)
{
    Assert.NotNull(document);
    Assert.Equal("Project1_detached", document.Title);
    var userWorksets = new FilteredWorksetCollector(document)
        .OfKind(WorksetKind.UserWorkset)
        .ToWorksets();
    Assert.NotEmpty(userWorksets);
    var openWorksets = userWorksets.Where(w => w.IsOpen).ToList();
    Assert.Single(openWorksets);
}
```

When working with workshared models, you may need to specify workset IDs to open. You can extract the available workset IDs from the test output logs. Look for log lines like these in the test output:

```
Revit.RevitTestModelHelper [INFO] 08:46:24.405: --- Workset Information ---
Revit.RevitTestModelHelper [INFO] 08:46:24.413: Central Model Path: Autodesk.Revit.DB.ModelPath
Revit.RevitTestModelHelper [INFO] 08:46:24.427: Total Worksets: 2
Revit.RevitTestModelHelper [INFO] 08:46:24.431: Workset Details:
Revit.RevitTestModelHelper [INFO] 08:46:24.441:   ID: 0, Name: 'Workset1', Status: CLOSED, READ-ONLY, Owner: No Owner
Revit.RevitTestModelHelper [INFO] 08:46:24.447:   ID: 183, Name: 'Shared Views, Levels, Grids', Status: CLOSED, READ-ONLY, Owner: No Owner
```

Use these IDs in your test attribute:

```csharp
[RevitFact(@".\Project1.rvt", WorksetsToOpen = [0, 183], DetachOption = DetachOption.DetachAndPreserveWorksets, CloseModel = true)]
public void OpenSpecificWorksets(Document document)
{
    // ...test code...
}
```

---

## Advanced
- **Debugger**: Smart attach/detach, multi-VS support
- **Logging**: Detailed workset/model logs, configurable level
- **CI/CD**: Works with `dotnet test` and build pipelines

---

## Requirements
- Autodesk Revit 2025+
- .NET 8.0
- Visual Studio or `dotnet test`
- .NET Framework 4.8 (for debugger helper)

---

## How It Works
1. **Discovery**: Finds `[RevitFact]` tests
2. **Communication**: Connects to Revit via named pipes
3. **Model Loading**: Opens models with worksharing config
4. **Debugger Setup**: Attaches debugger if needed
5. **Execution**: Runs tests in Revit
6. **Reporting**: Results to Test Explorer/CI
7. **Cleanup**: Detach debugger, clean resources

---

## Example tests


See the following files in the [MyRevitTestsXunit](./MyRevitTestsXunit/) project for real-world test examples:
- [RollbackTests.cs](./MyRevitTestsXunit/RollbackTests.cs)
- [OpenLocalModelTests.cs](./MyRevitTestsXunit/OpenLocalModelTests.cs)
- [ApplicationTests.cs](./MyRevitTestsXunit/ApplicationTests.cs)
- [CancellationTokenTests.cs](./MyRevitTestsXunit/CancellationTokenTests.cs)
- [CloudModelTests.cs](./MyRevitTestsXunit/CloudModelTests.cs)

---

## CI/CD Pipeline Documentation

For details on how to manage and configure CI/CD for this repository, see [CI/CD Pipeline Guide](.github/pipeline-readme.md).
