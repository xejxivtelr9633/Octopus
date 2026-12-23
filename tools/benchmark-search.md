# Explorer search benchmark

Run from the repository root with the pinned .NET SDK. The benchmark uses the AwAUI headless Explorer panel, a 380 × 580 window and software rendering. Normal app tests run a one-file smoke case for each mode. Setting the variables below runs the larger workload from [PR #342](https://github.com/AIDotNet/Octopus/pull/342) and a separate file name workload.

```sh
set -eu
mkdir -p artifacts
out=$(mktemp -d "$PWD/artifacts/search.XXXXXXXX")
root="$out/runtime"
git init -q "$root"
git -C "$root" fetch --depth=1 --no-tags https://github.com/dotnet/runtime.git acc36b69ac22b48b2f004810b8a231e83dd3568c
git -C "$root" checkout -q --detach FETCH_HEAD
git -C "$root" ls-files | wc -l  # 57,893 tracked files

dotnet build tests/Octopus.App.Tests -c Release
host=tests/Octopus.App.Tests/bin/Release/net11.0/Octopus.App.Tests
for run in 1 2; do
  OCTOPUS_SEARCH_BENCHMARK_ROOT="$root" \
  OCTOPUS_SEARCH_BENCHMARK_OUTPUT="$out/content-$run.json" \
  OCTOPUS_NAME_BENCHMARK_ROOT="$root" \
  OCTOPUS_NAME_BENCHMARK_OUTPUT="$out/names-$run.json" \
  "$host" -class Octopus.App.Tests.Explorer.FileSearchPerformanceTests
done
printf 'Results in %s\n' "$out"
```

Each mode uses a new isolated host. A cold query starts without an in-process search index. OS file caches are left intact. Keep other builds and tests idle while measuring.

- Content uses one cold query, a 10-second indexing interval, eight untimed warmups, 48 timed queries and one three-character query. Check `Indexed` before treating warm samples as indexed.
- Name uses one cold and 12 subsequent queries. The file name service walks the workspace each time.
- `Milliseconds` runs from entering the complete query to the rendered result frame. `InputDelayMs` ends at search submission and `SearchMs` covers the wait for results. The clock excludes setup and result hashing.
- Compare `Matches`, `Files`, `Rows`, `Truncated` and `ResultSha256` for the same mode and query before comparing timings. Hashes cover the ordered AwAUI results and differ from the old Avalonia row format. The desktop caps content results at 120 and name results at 200. Name samples mark a full page as truncated. Content can also be truncated by per-file limits.

For the warm P95, pool only the `warm` samples for that mode across both runs. Report cold and short queries separately. Keep the corpus, UI backend and result limits fixed across comparisons.
