Patch 5 — build warnings cleanup (+ InitializeComponent explanation)

Base commit: eba05b7 ("error init") — applies on top of phase 4.3 as pushed.

Verification (fresh clone + this patch): dotnet build src/Echo.Desktop = 0 warnings, 0 errors;
dotnet test tests/Echo.Core.Tests = 132 / 132 passed.