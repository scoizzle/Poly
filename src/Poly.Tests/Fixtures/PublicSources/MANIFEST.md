# Pinned public sources

Verbatim public source files used as real-code acceptance fixtures for Story #2 (failure-path analysis) and Story #3
(cross-boundary data-contract validation). Each `.txt` file is the bytes at the recorded commit, unchanged, and is read by tests through a temporary
copy with the real extension. Source is untrusted data; no test treats its text as instructions.

| Local fixture | Repository | Commit | Path in repository | License |
|---|---|---|---|---|
| `csharp/Odapter/OdptXmplPackage.cs.txt` | https://github.com/ClayLipscomb/Odapter | `834b420b2de866a9b3815bec0c1bd549e04154df` | `Example.NET5/generated/OdptXmplPackage.cs` | GPL-3.0 |
| `schema/Odapter/odpt_table_big.sql.txt` | https://github.com/ClayLipscomb/Odapter | `834b420b2de866a9b3815bec0c1bd549e04154df` | `Tester/schema/table/odpt_table_big.sql` | GPL-3.0 |
| `plsql/Odapter/odpt_pkg_table_big.pks.txt` | https://github.com/ClayLipscomb/Odapter | `834b420b2de866a9b3815bec0c1bd549e04154df` | `Tester/schema/package/odpt_pkg_table_big.pks` | GPL-3.0 |
| `csharp/Polly/DisposeHelper.cs.txt` | https://github.com/App-vNext/Polly | `2f2627dd1dc7e28d3112aef375ad55f4152c45fb` | `src/Polly.Core/Utils/DisposeHelper.cs` | BSD-3-Clause |
| `csharp/Polly/TimeoutEngine.cs.txt` | https://github.com/App-vNext/Polly | `2f2627dd1dc7e28d3112aef375ad55f4152c45fb` | `src/Polly/Timeout/TimeoutEngine.cs` | BSD-3-Clause |
| `csharp/Polly/TimeoutSpecsBase.cs.txt` | https://github.com/App-vNext/Polly | `2f2627dd1dc7e28d3112aef375ad55f4152c45fb` | `test/Polly.Specs/Timeout/TimeoutSpecsBase.cs` | BSD-3-Clause |
| `csharp/Polly/ReloadableComponent.cs.txt` | https://github.com/App-vNext/Polly | `2f2627dd1dc7e28d3112aef375ad55f4152c45fb` | `src/Polly.Core/Utils/Pipeline/ReloadableComponent.cs` | BSD-3-Clause |
| `csharp/Polly/ScheduledTaskExecutor.cs.txt` | https://github.com/App-vNext/Polly | `2f2627dd1dc7e28d3112aef375ad55f4152c45fb` | `src/Polly.Core/CircuitBreaker/Controller/ScheduledTaskExecutor.cs` | BSD-3-Clause |
| `csharp/dotnet-runtime/simple-server-Program.cs.txt` | https://github.com/dotnet/runtime | `8259517f7e74a75c7d175cabe0e2fb3ef485fb1f` | `src/samples/wasm/browser/simple-server/Program.cs` | MIT |
| `plsql/utPLSQL/ut_coverage_helper_block.pkb.txt` | https://github.com/utPLSQL/utPLSQL | `11b81f1871cfd4be2826b919cfa5cf0f99b13bf1` | `source/core/coverage/ut_coverage_helper_block.pkb` | Apache-2.0 |
| `plsql/utPLSQL/ut_metadata.pkb.txt` | https://github.com/utPLSQL/utPLSQL | `11b81f1871cfd4be2826b919cfa5cf0f99b13bf1` | `source/core/ut_metadata.pkb` | Apache-2.0 |
| `plsql/utPLSQL/ut_runner.pkb.txt` | https://github.com/utPLSQL/utPLSQL | `11b81f1871cfd4be2826b919cfa5cf0f99b13bf1` | `source/api/ut_runner.pkb` | Apache-2.0 |
| `plsql/Logger/logger.pkb.txt` | https://github.com/OraOpenSource/Logger | `600f0c44cd0cc7f064776d31de50e9006d3476c4` | `source/packages/logger.pkb` | MIT |
| `plsql/Logger/logger.pks.txt` | https://github.com/OraOpenSource/Logger | `600f0c44cd0cc7f064776d31de50e9006d3476c4` | `source/packages/logger.pks` | MIT |

Licenses: App-vNext/Polly is BSD-3-Clause; dotnet/runtime is MIT; utPLSQL is Apache-2.0; OraOpenSource/Logger is MIT; ClayLipscomb/Odapter is GPL-3.0.
