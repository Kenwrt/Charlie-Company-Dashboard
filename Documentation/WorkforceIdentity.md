# Workforce identity and Mission Tracker

## Available in CentCom

An administrator can open Workforce, select a worker and choose Employment, compensation and login. Link the existing dashboard account explicitly. Verify both the worker and login before saving. Each operation permits only one current worker for a given login. A person who works across locations can have different employment details at each. A worker may remain unlinked.

Worker type, business title, compensation, hourly cost rate and security role are independent. Keep the loaded cost of labor in job costing. Store a payroll system reference in employment details. Use the private profile for tax identifiers and private Tax form uploads for completed forms. A file on record does not establish signature validity or tax classification. Review it separately. Changing employment details or deactivating a worker does not disable logins. Continue to disable user access separately in both products.

## Recommended rollout for one invitation

1. Choose one OpenID Connect issuer with MFA, account recovery and revocation. Configure separate clients for CentCom and the Mission Tracker web and mobile apps. Job Tracker remains outside this integration. Use authorization code flow with PKCE and the system browser on mobile. Keep existing local sign-in available through a staged pilot.
2. Associate the issuer and immutable subject with an internal person ID. Map this person to the dashboard account, explicit Mission membership and per-operation worker records. Require verified ownership of both existing accounts before linking. Never merge by email or name alone.
3. An authorized administrator selects operations, CentCom role and Mission capabilities separately. Issue one expiring, single-use invitation that requires verified sign-in and records redemption. Provision each product idempotently and record partial failures for retry. No permissions are inferred from pay, title or worker type.
4. Validate issuer, audience and membership at each API. Recheck operation and job access server-side. Grant field capture, receipt visibility and supervision separately. Do not map CentCom Administrator to Mission platform administrator. Keep pay, tax identifiers, forms and payroll references out of identity tokens and Mission storage.
5. Pilot with an administrator, manager, field worker and blocked account. Verify MFA, cross-operation denial, token expiry, logout and preserved unsynced captures. Maintain a rollback path to the existing accounts. Revoke both app sessions and memberships on offboarding. Preserve historical job links and isolate pending uploads until reviewed.

## Tax and payroll onboarding proposal

Have payroll confirm the worker classification and required forms. Use an authenticated onboarding task for each required document. Prefer a payroll provider's hosted tax workflow and retain a verified completion reference. For a custom electronic W-9 workflow, use the applicable IRS form, certification and final signature step, verify signer identity, retain access and signature evidence, and support a reproducible copy. Obtain payroll review before activation.

Restrict sensitive records to a dedicated personnel permission with reauthentication, access logs and a retention schedule. Do not email completed forms or send tax identifiers to Mission. Export approved time only after payroll mapping and review, with a unique batch ID and reconciliation against payroll results.

## References

- [IRS worker classification](https://www.irs.gov/businesses/small-businesses-self-employed/employee-common-law-employee)
- [IRS contractor forms](https://www.irs.gov/businesses/small-businesses-self-employed/forms-and-associated-taxes-for-independent-contractors)
- [IRS electronic W-9 guidance](https://www.irs.gov/pub/irs-drop/a-26-20.pdf)
- [OAuth for native apps](https://www.rfc-editor.org/rfc/rfc8252.html)
