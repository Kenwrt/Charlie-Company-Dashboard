# Mission Tracker companion

Phase 9 implements both ends of the connection. It is disabled until separately configured. No live operation, migration, provider or deployment is authorized by this document. Native CompanyCam synchronization remains independent.

## Binding one operation

1. Prepare the Dashboard migration 20261216180000_MissionCompanion and Mission database source 006_mission_directory.sql in their respective databases. Use the existing migration sequence for each product. Plan a rollback before applying anything.
2. In Dashboard protected settings, define Mission__Origin as the HTTPS root of Mission Tracker. For each Mission__Bindings__0 entry supply LocalId (active Dashboard operation), Operation (Mission operation GUID), Organization (Mission organization GUID), Account (exact scoped source company identifier), Credential (unique random key of at least 32 characters), and optionally WebhookSecret (independent random key of at least 32 characters). Increment the array index per binding. Do not bind a consolidated provider account to an individual branch. A supplied source company_id must agree with Account.
3. Mission requires Edition set to Mission, DashboardOrigin set to the Dashboard HTTPS root and Connections__{operation-guid}__Organization, Account, Provider, Credential and optional WebhookSecret. Provider must be Dashboard. Match both sides exactly. Maintain unique credentials per operation and never send raw keys in headers or URLs.
4. On authorized activation, enable Mission__Enabled on the Dashboard, Integrations__Enabled on Mission, and schedule import on the entitled Mission operation. The Dashboard writes a separate projection after a successful Housecall Pro cache save. A subsequent source refresh populates it. The initial projection can span multiple polling cycles. Never infer removal from absent records. Only a newer explicit deleted_at retires a source record.
5. For reference publication enable Publish on the binding, Integrations__AllowDashboardPublication on Mission and publication in operation administration. Extended and Integrations__AllowExtendedReferences separately permit videos and shareable notes. Viewing and Integrations__AllowDashboardViewing separately permit the viewer. Leave all switches off outside the approved pilot.

## Schedule and publication

GET /api/v1/mission/operations lists only the signed operation identified by X-Mission-Operation. Under /api/v1/mission/operations/{operation}, GET changes?cursor= returns up to 100 items and a continuation. Null Next ends a sweep. Each sweep rereads current versions so updates to earlier rows are picked up. GET employees returns active mapped employee identifiers. POST documentation records only opaque references and their revisions. Idempotency-Key must match the event. Withdrawals suppress presentation without deleting source media. Polling remains authoritative if the optional signed refresh notification is unavailable.

The request proof is HMAC-SHA256 using the operation credential, encoded as hexadecimal in the Bearer field. Sign UTF-8 lines separated by LF in order: HTTP method, path including query, organization GUID, account ID, X-Mission-Time in Unix seconds, X-Mission-Nonce as a fresh GUID, uppercase SHA-256 hex of the exact request bytes. GET has an empty body. The receiver checks the active operation, five-minute clock window and durable nonce uniqueness. Keep clocks synchronized. The optional empty refresh POST uses the separate webhook secret and signs refresh.{operation}.{eventId}.{timestamp}.

Customer IDs and estimate/option references come from source data. Missing identity, conflicting conversion, incomplete schedule records or unmapped employee assignments require review. A missing schedule remains unscheduled. Crew membership is separate from the primary employee. Missing arrays preserve prior values. Explicit empty arrays clear them. Contact details fill blank fields and preserve local corrections.

## Trench scan PDFs

The signed scan-pdfs routes use the existing per-operation publication binding. GET returns the accepted version and revision per scan. POST carries a four-byte big-endian metadata length, UTF-8 metadata and the PDF in one signed body (64 MiB maximum). Zero pages with no PDF withdraws an existing reference. The receiver requires the exact account, local operation, work kind and external ID in the active dispatch feed. It rejects receipt uploads for estimates. It stores PDFs privately using DocumentObjectStore under trench/scans. Versioned objects remain private when superseded. Only the current non-withdrawn reference is downloadable.

Job and estimate detail pages list matching PDFs under Trench scans. Downloads recheck the assignment and current source record. Receipts additionally require the finance policy and Administrator or LocalOperator access. Non-receipt PDFs are also queued for Housecall Pro delivery. Receipts are available from local Finance for manual accounting. No native CompanyCam changes or accounting entries are involved. The existing mission_reference schema supports these rows.

## Employee access

Dashboard binding Employees maps a source employee ID to a Dashboard Identity user ID. The feed requires current operation membership, confirmed email, no forced password change and no active lockout. Enable Integrations__EmployeeDirectory on Mission for managed enrollment. In Mission Administration, load active employees, select the immutable source identifier and enter the confirmed Mission account email. A Mission organization administrator must grant the enrollment. It creates a technician seat without receipt access and a matching assignment binding. The feed cannot create credentials, promote administrators or grant receipt access.

The worker renews active memberships for ten minutes. A successful directory read suspends missing or locked employees. Failed renewals expire automatically. Disabling the connection invalidates managed access. Remove the membership to revoke enrollment permanently. Existing independently managed users and manual assignment mappings retain their separate access rules. Review those separately before a pilot.

## Viewer handoff

Dashboard binding Viewers maps a Dashboard Identity user ID to a Mission Identity user ID. A current authorized Dashboard user opens a synchronized job or estimate. In the matching signed-in Mission operation select Connect Dashboard viewer and enter the one-time code in the Dashboard. Codes expire after two minutes. A new code revokes the previous pairing. The server exchanges the code with a signed proof tied to the mapped user. Neither application receives the other application's password.

The ten-minute read grant stays in server memory and requires a single Mission instance or sticky routing. Restarting Mission clears it. Disconnect clears Dashboard state. Each resource request checks current Dashboard role and operation access plus Mission account stamp, lockout, operation membership and publication permissions. Dashboard shows the current record or other work for its stable customer ID, including linked estimates. Only published entries appear. Receipt data and unshared text are excluded. Media is streamed through the authorized application and displayed using a temporary browser object URL.

## Pilot acceptance

Use a separately approved operation and synthetic records first. Exercise replay rejection, competing revisions, employee suspension, permission revocation, cross-operation denial, conversion conflicts, partial synchronization, viewing and withdrawal. Review supported appointment and employee fields against real provider responses. Keep CompanyCam and its existing routing unchanged. No historical migration, automatic account creation or automatic deletion is part of this connection.

## Connected staging

JobTracker includes tools/connected-staging.sh. Pass this Dashboard checkout as its argument on WrightServer Linux. The runner builds the two source trees in an isolated location. Its connected test hosts only the companion routes and the required Dashboard services on loopback HTTPS. It uses synthetic source records and the same viewer authorization and pairing exchange as the Dashboard timeline. No Dashboard production configuration or native CompanyCam worker is loaded. Never supply a shared database or production credential to the test runner.

## Operation recovery

Operations Admin offers separate Mission Tracker and CompanyCam recovery requests per active mapped operation. Only an administrator may queue them. DB01 records the actor and result and permits one unfinished request per destination per operation. Refresh status to see the worker result. Mission acceptance requests a fresh sweep and does not guarantee completion. Missing identifiers, incomplete records and conflicts need review in Mission.

Each binding uses a distinct active local ID, source company, Mission operation, service credential and webhook secret. ProjectsOnly excludes employee assignments from this documentation feed. ImportPhotos appends signed pages of dashboard-managed photos after the estimates and jobs. A new binding gets an initial source refresh. Incoming estimate webhooks only wake the worker. The authenticated scoped provider response supplies the data. Native CompanyCam synchronization operates independently.

CompanyCam recovery only uses CCD-owned links with matching account, location, source description and no native integration. It can create missing projects from linked estimate workspaces. Unlinked photos, uncertain upload acknowledgements and ownership conflicts require review. Recovered photo IDs are excluded from the normal estimate delivery path. CameraStart opts a separately mapped operation into automatic dashboard project creation from that point onward.

## General estimate gallery and job routing

For a publishing operation, the signed estimator-photo endpoint accepts normalized JPEG photos only. It validates operation credentials and a fresh nonce before reading the image, then checks the body digest and source link. The estimate gallery keeps Mission and CompanyCam photos together. Mission photos are excluded from the dashboard-to-Mission backfill. Post-conversion routing checks the source job identity, customer, time and active status. An ambiguous upload must be reconciled against the deterministic filename before any further attempt. Receipt and document scans are excluded. Native CompanyCam synchronization is independent.

## Historical projects and photo retention

Signed customer and project lookups use the operation, account and Housecall Pro customer ID. Historical project photo lists are requested individually. Routine dispatch retains the 60-day window.

The production Mission integration copies existing and new gallery and task photos to private project-photos/v1 keys in the configured dashboard R2 bucket. Original formats are preserved. The worker retries failed copies each minute and rechecks stored objects daily. Gallery and Mission photo reads can recover from R2 when the working file is unavailable. Removed records are excluded from reads and new copies. Existing archived bytes are retained pending explicit retention or purge instructions. Never make these objects public.

## Mission Companion design and estimator copies

The signed studio availability and submission routes use the existing dashboard DeckPreviewGateway. The operation must be active and opted into publication. Consent is required per brief. One request key represents one view. Revisions reuse the preceding result as their input. The protected request record in mission_reference retains the gateway asset and job for idempotent polling. Returned PNGs are archived before delivery. The estimator has its own R2 objects and gallery index. Job-only records without an estimate remain available on the scoped job detail. The estimator-video route accepts signed MP4 and WebM files up to 64 MiB.

New photos, design sources and outputs, videos and non-receipt PDFs are indexed in mission_reference and queued for Housecall Pro. A matching eligible job takes priority, otherwise a single unambiguous estimate option is required. Sending is claimed before transmission. Unconfirmed sends require read-back or review and are never automatically posted twice. Receipt PDFs remain restricted to authorized finance users on the dashboard and excluded from estimator and Housecall Pro delivery. No accounting entries are created. Existing accepted historical records are not automatically republished.
