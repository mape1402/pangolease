# PangoLease delivery standard replication (EC-349)

Explicit inventory retains six shipping libraries (core, CrowCast, MongoDB,
PostgreSQL, Redis, SQL Server), each on net8/net9/net10:18framework pairs. Original
VersionPrefix1.0.2, CrowCast1.1.0 and all provider/test dependency pins remain.
Samples/tests/tools stay nonpackable; snupkg, README, hero and icon are preserved.
The distributed sample omitted from the original solution is now included in the
verification graph; original product, provider and test source is unchanged.

The existing100percent line AND branch gate is retained on EACH original framework
and every shipping module, without an override to the weaker total statistic.
Original baseline139unit cases per runtime covers1970/1970sequence points and
486/486branches across all six modules. Keep the existing pinned Coverlet6.0.0
and OpenCover reports; added Cobertura evidence is bound to each framework before
the controller reads a representative report. Separate net10 symbol protocol
fixtures do not inflate product coverage. No exclusions or numeric negotiation.

`python eng/verify.py test` runs the unit coverage gate, symbol protocol tests,
and the original net10 functional suite. The suite executes configured provider
cases, skips cases with missing connection variables, and fails on a native
test failure, as it did in the original solution-level CI command.
`test-units` runs the unit coverage gate and symbol protocol tests only.

For a manual full-provider check, run `python eng/providers.py` with approved
shared local fixtures. The command requires all ten original cases to pass
and uses these six variables from the existing protected harness:

- PANGOLEASE_MONGODB_CONNECTION_STRING
- PANGOLEASE_MONGODB_REPLICA_SET_CONNECTION_STRING
- PANGOLEASE_MONGODB_STANDALONE_CONNECTION_STRING
- PANGOLEASE_SQLSERVER_CONNECTION_STRING
- PANGOLEASE_POSTGRES_CONNECTION_STRING
- PANGOLEASE_REDIS_CONNECTION_STRING

The fixture owner supplies isolated disposable SQL/PostgreSQL databases and
Redis/Mongo namespaces and verifies their cleanup; do not point tests at retained
application data. Native output is captured in protected tmpfs, sanitized before
retention and removed. Credentials must not enter commands, logs or messages.
The CI and publisher verification commands use the original fixture-dependent
test behavior. The manual report records full provider qualification only when
all ten cases pass.

Selected-VM original baseline verified five live localhost cases with shared
SQL2022/Mongo8: two SQL, two Mongo and expected majority-mode rejection on
standalone. Dedicated SQL and generated Mongo test databases were removed.
PostgreSQL2, Redis2 and positive replica-set Mongo1 remain unverified while shared
fixtures are unavailable. This baseline records only the five provider cases
that executed.

Read-only PR/main/release-source verification replaces source publishing and
source-ref/tag/release writes. Preserve v-prefixed changelog and the original
single nonempty release-marker contract. The paired private profile/caller names
only the six evaluated outputs. The registry row remains disabled. Existing
authenticated exact-source reconciliation, immutable versions/content-equality
retries, private retention/privacy and reader receipts stay shared boundaries.
Independent source/profile review, authorized rebase-only integration, separately
reviewed first-run boundary and matched installed cohort remain gates. Public
release still needs current complete-delivery human acceptance and final stable
qualification. No dispatch, activation, package publication or deployment occurs.

The bounded public-only verifier reads PE/PDB metadata without executing downloads;
synthetic transport and local packages do not prove public availability or native
hosted-Git SourceLink. Actual feed/readers, QA/UAT and human acceptance remain
separate. Rollback reverts only the migration commits, retaining source data,
published packages, unrelated registry entries and publisher security boundaries.
