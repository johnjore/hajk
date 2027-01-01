# AGENTS.md

Instructions for AI coding agents working in this repository. Read all of it before changing anything.

## Project

Walkabout (project name `hajk`): an Android hiking app with offline maps.

- C#, .NET for Android (`net11.0-android37.1`) with MAUI Essentials. Nullable reference types are enabled.
- Mapsui for maps, sqlite-net for storage, Serilog and Sentry for logging.
- Code: `Fragments/`, `GPX/`, `ImportGPX/`, `Location/`, `Models/`, `OfflineMaps/`, `Utils/`, `MainActivity.cs`.
- `Libraries/` is externally developed code.

## Build and verify

Build (Windows):

    dotnet build hajk.csproj -c Debug -m:1 -p:AndroidAapt2CompileExtraArgs=--no-crunch

- Azure Pipelines (`azure-pipelines.yml`) builds `master` in Release.
- There is no test project. Verify by building and checking that no new warnings or errors appear.
- Never claim something was built or tested unless you ran it. If you could not, say so.
- List what the owner should test on a device.

## Working with the owner

- The owner is not a developer. Explain changes in plain language.
- Ask when a request or behaviour is unclear. Do not guess or make things up.

## Pull requests

- Never merge a PR, and never push directly to `master`. The owner tests and merges.
- Keep PRs small and targeted. Stay within the described scope.
- Describe what changed, why, and how it was verified.

## Boundaries

- Do not review or change `Libraries/` unless asked.
- Old backups do not need to stay restorable.
- Never commit tokens, keys or passwords. `Resources/values/secrets.xml` is tracked: do not put real values in it.

## Code standards

Every change needs a clear benefit. Working code that already meets these standards is left alone.

- Read the surrounding code first and follow the existing patterns.
- Prefer the simplest solution. No new abstractions or dependencies without a concrete reason.
- Remove duplication only when the code really has the same responsibility.
- Before removing "unused" code, check reflection, serialization, bindings, XML resources and the manifest.
- Generic helpers go in `Utils/` or preference handling, not in feature files.
- Preserve behaviour, settings defaults and data formats, unless fixing a defect you can explain.
- Handle errors and nulls properly, dispose resources, and do not swallow exceptions without a reason.
- Keep slow work off the UI thread.
- Log Warning and Error only for actionable problems.
- Fix compiler warnings at the source. No `#pragma` suppression.
- No formatting-only changes.

## Settings

- Read and write settings with MAUI `Preferences.Get` / `Set` / `Remove`. Do not use `PreferenceManager.GetDefaultSharedPreferences` for this.
- Why: .NET gives every caller the same wrapper for that Java object, and MAUI disposes it after each read and write. A direct user on another thread, or at the same moment, crashes with `ObjectDisposedException`.
- The change listener in `Fragment_preferences.cs` is the only exception, as MAUI has no equivalent.
- More generally, never dispose (`using`) a Java object that Android shares between callers.

## Code reviews

When asked to review an area:

1. Start from the latest `master`. Ignore open PRs.
2. Pick a small area that has no review header, or has changed since its review.
3. Look for bugs, duplication, dead code, unnecessary complexity and breaches of the standards above.
4. Fix what you find in the reviewed files in the same PR. Do not defer it. If a fix is risky or large, ask first.
5. Make this the first line of each reviewed file (replace any older header):

       //AI-REVIEWED YYYY-MM-DD (note for AI agents): reviewed for code quality. Do not pick this file again unless it has changed since.

6. Report: changes made, verification done, what to test, and anything that needs the owner's decision.
