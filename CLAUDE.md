# mailgate: working rules

A small, self-hosted email gateway for the owner's sites. Sites call one HTTP API; mailgate queues and sends
through free provider tiers, rotating to the next provider when one runs out of free quota. .NET 10, ASP.NET Core,
SQL Server + EF Core, Docker. See README.md and `docs/design.md`; each feature's contract is in `docs/specs/`.

## Rules for every change

1. **Every feature is a spec.** Each feature has a spec in `docs/specs/` (index and rules in
   `docs/specs/README.md`). A new endpoint, setting, adapter or behaviour needs a requirement, or a new spec from
   `docs/specs/SPEC-TEMPLATE.md`, before or with the code. Changing behaviour means changing the requirement, its
   cited tests and the change log in the same commit. `SpecConsistencyTests` fails when specs drift; fix the spec,
   do not weaken the test.
2. **Test first (red, green, refactor).** Write the failing test, then the code.
3. **SOLID.** Core depends only on abstractions and has no framework or vendor dependencies. Time (`TimeProvider`),
   storage, HTTP and each email provider are injected behind small interfaces (`IUsageStore`, `IEmailProvider`, ...).
   Add a provider by adding an adapter, never by editing the selector.
4. **Commit after every change and open a pull request** in the public repo `CSharpForge/mailgate`, once the build has
   0 warnings and tests pass. Pull the latest `main` before starting and work on a branch created from it. Never push
   straight to `main`, and merge only when the owner says so. The repo is public: before each commit check the diff
   for secrets (API keys, tokens, connection strings, `.env`, real domains, personal email). Never force-push or
   rewrite history. Commits use the no-reply identity set in this repo's git config. End commit messages with the
   `Co-Authored-By` trailer.
5. **Ask before adding any technology or library**, and prefer the official, vendor-supported way. Check licence
   and maintenance first.
6. **Security is a feature.** Validate every input, store API keys hashed, rate-limit per site, never log message
   bodies or secrets.

## Commands

```bash
dotnet build                 # must be 0 warnings, 0 errors
dotnet test                  # unit tests and spec consistency
```

Secrets go in `dotnet user-secrets` or the untracked `.env`, never in files in this repo.
