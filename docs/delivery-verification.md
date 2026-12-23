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

`python eng/verify.py test` requires units, symbol protocol and ALL ten original
functional provider cases. `test-units` is a scoped local diagnostic, not complete
qualification. `python eng/providers.py` fails closed on absent variables,
external endpoints, partial/native-success/skipped/substituted outcomes. It does
not provision infrastructure. Supply shared local fixture configuration through
the protected existing harness using these six variables:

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
Original direct test discovery remains opt-in and may skip; it does not establish
full provider qualification. Shared fixtures are required in PR/main, release and
private-controller qualification; no per-feature base service is created.

Selected-VM original baseline verified five live localhost cases with shared
SQL2022/Mongo8: two SQL, two Mongo and expected majority-mode rejection on
standalone. Dedicated SQL and generated Mongo test databases were removed.
PostgreSQL2, Redis2 and positive replica-set Mongo1 remain unverified while shared
fixtures are unavailable; the existing Eva coordination is retained. No overall
provider/test gate or package publication can pass on that partial evidence.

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
