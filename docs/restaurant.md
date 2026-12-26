# Restaurant desktop sample

`RestaurantLegacyApp` is a separately distributed WinForms/SQLite application, not a project in this repository. Its source, solution, installer, executable, database and standalone CRUD tests belong to its own folder/repository. It has no AI project or ASP.NET dependency. Default GUI launch seeds only a completely empty operational database. `--db` selects a database; `--seed --calendar-demo` prepares the four-week sample headlessly. Old `--seed`/`--holiday-demo` fixtures remain available for baseline tests.

## Calendar and data

One Week/Day/Range navigation bar controls all tabs, from the current Pacific Monday through the Sunday after 26 future weeks. Business hours are noon-10 p.m.; hourly cells start at 12:00 through 21:00.

The Staffing tab combines shift CRUD, daily two-shift coverage, leave requests and flexible-shift proposals. Shift presets are noon-5 p.m. and 5-10 p.m. Seed data covers 28 days starting today: twelve rotating employees, 280 shifts, 476 bookings and approved/pending requests.

Daily inventory spans the same selected dates and includes Steak, Vegetables, Seafood, Rice and Dairy. Dated availability overrides legacy undated stock. Once dated planning exists, absent dates are `Not planned`, with nullable availability/shortfall rather than invented zero stock. Daily demand counts each booking's guests once; duration does not consume stock repeatedly.

## Semantics and persistence

- Reservations occupy half-open intervals; old no-end rows retain one-hour starting-slot behavior.
- Staffing is `ceil(covers/10)`, counting full-hour server shifts. Approved leave removes coverage; approved flexible requests replace the employee's identified shift interval.
- Pending requests are potential risks; rejected requests have no effect. Invalid employee association/conflicting approved changes are explicit errors.
- Capacity counts guests against forty seats, not assigned tables.
- Ingredient demand is all guests times each ingredient's units-per-cover, regardless of menu label; this is a simplified planning assumption.
- The app owns Reservations, StaffShifts, InventoryItems, StaffRequests and InventoryAvailability. Sample initialization creates required tables/adds nullable reservation end times. AI runtime never changes that schema.
- CRUD and range calculations use short-lived SQLite connections and consistent read transactions. Existing data is never silently reseeded.

## Independent launch

The published shortcut uses only `--db`; it has no AI URL/key arguments. Preparation writes an external discovery sidecar beside the executable. All AI interaction is through a separate [companion webpage](../README.md), so stopping the service/bridge/container does not change desktop controls or CRUD behavior.

There is no employee master/immutable identity system, table assignment, recipe management, production authentication or multi-user conflict resolution. Overlapping shift records are counted separately; review these semantics before production use.
