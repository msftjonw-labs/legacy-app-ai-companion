# General tabular analysis

The integrated companion does not require application-specific business profiles.
Registration validates a discoverable authorized schema, not the presence of
reservations, staffing or any other domain entity. SQLite, SQL Server and named
JSON record arrays are supported. Closing the authorization popup still grants
no operational access.

## Question to evidence

1. Read the current schema through the authorized host bridge.
2. Give local Phi the question, collection/field names and current UTC date.
   Credentials and operational records are not sent to the planner.
3. Require a strict JSON plan. Unknown properties, invented fields, ambiguous
   collections, unsupported operations and excessive limits are rejected.
   One bounded correction attempt is allowed; there is no success-shaped fallback.
4. Read only fields needed by the plan in one bounded source snapshot. Count-only
   reads do not read unnecessary payload fields. Recheck source consent, declared
   SQL Server target, and current schema before executing.
5. Execute deterministic filters/aggregates in the service. Return the plan,
   calculated rows, source/matching counts, observation time and limitations.
   The model never executes SQL, alters records or supplies authoritative numbers.

Supported operations are selected rows; AND filters (`eq`, `ne`, `lt`, `le`,
`gt`, `ge`, `contains`, `isNull`, `notNull`); comparisons with literals or other
columns; count/sum/average/min/max; numeric field products; grouping by up to
three fields; and sorting. Text equality/containment ignore case. Ordered filters
require numeric or ISO date operands. Null operands do not match non-null filters.
Count counts rows; numeric aggregates reject missing/non-numeric values. Empty
numeric aggregates are null, not invented zero. Decimal overflow fails explicitly.

A JSON schema/selection read parses the complete bounded export to discover
record field names; only selected scalar values leave the host bridge. SQL Server
and SQLite use metadata discovery and selected-column queries.

A plan selects one collection, at most 16 output fields, eight filters and eight
measures. Reads allow 10,000 rows and a 16 MiB mapped payload; a larger complete
source fails rather than truncates. Output shows at most 100 rows but aggregates
use all matching records. Source schema discovery is bounded to 100 collections
and 256 fields each; model schema input is capped at 8,000 characters.

## Meaning and uncertainty

Names alone cannot establish price meaning, currency, units, identities,
threshold policies or causality. The planner is instructed to ask for clarification
when the question needs an unestablished meaning. Clarification requests schema
discovery but fetch no selected record snapshot. Clarify in the next question; meanings are
not persisted as hidden profiles. The displayed plan remains subject to human
review because a structurally valid plan can still misinterpret a question.

Joins, cross-database queries, forecasts, inferred domain rules, arbitrary SQL
and operational edits are unsupported. Expose a trusted flattened view/export
when a question requires relationships. Relative dates may need explicit ISO
bounds. Generic analysis does not preserve the former integrated restaurant
staffing/capacity scenarios; the separate dashboard/rule library remains unchanged.

The integrated `/api/analysis` accepts `version: 1`, `applicationId: "general"`,
`registrationId`, and `query`. It returns a `TabularResult`, not the former
restaurant alert/range response. Clients must adapt to this intentional change.
The legacy `/snapshot` bridge route remains for existing mapped consumers;
general analysis uses authenticated `/registrations/{id}/schema` and
`/registrations/{id}/tabular` routes instead.

Use `--verify-tabular-model` on the built service with `LEGACYAI_MODEL_PATH`
pointing to approved cached model assets to verify actual local planning using
synthetic data. This does not authorize or query an application database.
