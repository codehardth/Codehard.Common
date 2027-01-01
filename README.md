# Codehard.Common

Reusable .NET libraries for C# applications. Choose a package by the task you need to solve. Each guide lists the NuGet IDs, examples and tests for that part of the repository.

| Guide | Use cases |
| --- | --- |
| [Common](src/Codehard.Common/README.md) | Format Thai text, return paginated MVC results, model domain rules or generate specifications. |
| [Functional](src/Codehard.Functional/README.md) | Model absence and failure with LanguageExt, run effects in controllers or compose database and messaging operations. |
| [Infrastructure](src/Codehard.Infrastructure/README.md) | Map domain types in EF Core, save record changes, replace child collections or configure a design-time context. |

For EF Core, use [Option queries](src/Codehard.Functional/Codehard.Functional.EntityFramework/OptionQueries.md) to filter on optional values, [Seq navigations](src/Codehard.Functional/Codehard.Functional.EntityFramework/SeqNavigation.md) to map immutable child collections and [change tracking](src/Codehard.Infrastructure/Codehard.Infrastructure.EntityFramework/CHANGE_TRACKING.md) to persist record edits. You can use them in the same application.

The [restaurant ordering example](example/Codehard.Restaurant/README.md) shows how to validate an order with `Apply` and `Traverse`, save draft edits with EF Core and inspect an `Eff` result.

## Try it in a console app

The 4.x preview targets .NET 10. The functional packages use LanguageExt.Core 5.0.0-beta-78 and the EF integrations target EF Core 10. Keep Codehard packages on the same release when combining them. Upgrading an MVC app from an earlier release? Read [changes in preview.3](src/Codehard.Functional/README.md#upgrade-an-mvc-app-to-preview3) first.

```sh
dotnet new console -n ScoreDemo -f net10.0
cd ScoreDemo
dotnet add package Codehard.Functional --version 4.0.0-preview.4
```

Replace `Program.cs` with this example and run `dotnet run`. A score of zero is valid, so the caller needs to distinguish it from an empty sequence.

```csharp
using System;
using System.Linq;

static string FirstScore(int[] scores) =>
    scores.FirstOrNone().Match(
        Some: score => score.ToString(),
        None: () => "No scores");

Console.WriteLine(FirstScore([]));     // No scores
Console.WriteLine(FirstScore([0, 7])); // 0
```

## Build and test from source

Use the .NET 10 SDK from the repository root. [Codehard.Core.sln](src/Codehard.Core.sln) includes all three areas and is the solution that [CI](.github/workflows/ci.yml) builds and tests. The smaller area solutions include only a subset of projects.

```sh
dotnet build src/Codehard.Core.sln -c Release
dotnet test src/Codehard.Core.sln -c Release --no-build --filter 'FullyQualifiedName!~Codehard.Functional.Marten.Tests'
```

The filter skips the [Marten integration test](src/Codehard.Functional/Codehard.Functional.Marten.Tests/QueryableExtensionTests.cs). To include it, prepare a local PostgreSQL database named `marten_testing` with the test's connection settings and permission to create schemas, then remove the filter. CI runs the whole solution with PostgreSQL 16 and repeats the Option query tests on PostgreSQL and SQL Server 2022. The [Option query guide](src/Codehard.Functional/Codehard.Functional.EntityFramework/OptionQueries.md) shows how to run them locally.

## Publishing to NuGet.org

The [publish workflow](.github/workflows/main.yml) uses NuGet Trusted Publishing. A push to `main` runs the full CI suite, then builds and stages the release packages before requesting a short-lived key. A failed test stops the release. Pull requests that touch the source tree, packaging workflow or consumer run the packaging checks without publishing. CI checks both the declared release and a unique CI version. Only the declared release on a push to main can reach the publish job.

The [release manifest](.github/consumer/packages.txt) defines the 14 packages. The verifier checks their IDs, versions, license, area READMEs and assembly layout. A [standalone consumer](.github/consumer/Program.cs) restores exact versions from the staged feed with empty caches, compares the restored archives byte for byte by SHA-256 and exercises SQLite, Db workflows, Option and Seq queries, an update, HTTP 404 and migration compilation. The [API comparison](.github/consumer/compare-api.sh) checks against preview.3 and permits only the documented removal of EffDbContextGenerator. Projects that used the EF package as an analyzer should remove that analyzer registration and use the Db workflows in the [Functional guide](src/Codehard.Functional/README.md).

To repeat the checks on Linux with the .NET 10 SDK, Python 3, Bash, unzip and NuGet.org access, run these commands from the repository root. Use a new output directory on every run.

```sh
out=$(mktemp -d)
version=$(dotnet msbuild src/Codehard.Functional/Codehard.Functional/Codehard.Functional.csproj -p:Configuration=Release -getProperty:PackageVersion)
dotnet build src/Codehard.Core.sln -c Release -p:ContinuousIntegrationBuild=true
dotnet pack src/Codehard.Core.sln -c Release --no-build -o "$out/packed"
python3 .github/scripts/verify-release.py "$out/packed" "$version" "$out/release"
bash .github/consumer/test.sh "$out/release" "$version"
bash .github/consumer/compare-api.sh "$out/release" "$version"
```

### Configure a release

1. In [NuGet Trusted Publishing](https://www.nuget.org/account/trustedpublishing), create a GitHub policy for owner `codehardth`, repository `Codehard.Common` and workflow `main.yml`. Leave the environment blank. The account needs permission to publish every release package.
2. Set the GitHub Actions secret `NUGET_USER` to the profile name that created the policy. An email address or API key will fail here. A repository variable of the same name also works, with the secret taking precedence.
3. Match every package version to [Codehard.Functional](src/Codehard.Functional/Codehard.Functional/Codehard.Functional.csproj). Add new package IDs to the release manifest and the relevant guide, then update the verifier's expected package count.

The workflow skips published versions and preserves existing tags. After correcting the policy or username, rerun failed jobs. If the package artifact has expired, rerun all jobs.

## License

[MIT](LICENSE)
