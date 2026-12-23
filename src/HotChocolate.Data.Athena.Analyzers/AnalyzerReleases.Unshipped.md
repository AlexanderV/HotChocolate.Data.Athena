; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ATHENA001 | Athena.Cost | Warning | A property named like a partition column without [AthenaPartition]
ATHENA002 | Athena.Security | Warning | SQL text built by interpolation or concatenation
ATHENA003 | Athena.Paging | Warning | A paged field whose rows have no order
ATHENA004 | Athena.Cost | Warning | AllowFullScan without a reason
