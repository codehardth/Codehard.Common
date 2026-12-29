# Codehard.Common

A repository contains common code for all Codehard projects.

### Available Projects
- [Codehard Common](https://github.com/codehardth/Codehard.Functional/tree/main/src/Codehard.Common) - A library contains common code for BCL and ASP.NET Core.
- [Codehard Functional](https://github.com/codehardth/Codehard.Functional/tree/main/src/Codehard.Functional) - A library contains common code related to functional programming based on LanguageExt.
- [Codehard Infrastructure](https://github.com/codehardth/Codehard.Functional/tree/main/src/Codehard.Infrastructure) - A library contains common code for infrastructure layer, like Entity Framework.

### Publishing to NuGet.org

The [publish workflow](.github/workflows/main.yml) uses NuGet Trusted Publishing.
Before merging a release into `main`, configure the following settings.

1. In [NuGet Trusted Publishing](https://www.nuget.org/account/trustedpublishing), create a GitHub policy for owner `codehardth`, repository `Codehard.Common`, and workflow file `main.yml`. Leave the environment blank. The account needs permission to publish all release packages.
2. Set the GitHub Actions repository secret `NUGET_USER` to the NuGet profile name that created the policy. A repository variable with the same name also works. The secret takes precedence. Use the profile name, not an email address or API key.
3. Keep the package versions aligned with `Codehard.Functional`. When adding a package, include its ID in the workflow's release list.

A push to `main` builds and stages the packages before requesting a short-lived key. A pull request changing the workflow runs the packaging check only. The publish job skips versions already on NuGet.org and the tag job leaves existing tags in place.

After correcting a policy or username, rerun failed jobs on a run that uses this workflow. If the package artifact has expired, rerun all jobs.
