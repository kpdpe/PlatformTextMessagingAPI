# SMS trigger rollout

Status: SMS trigger settings GET/PUT Lambdas deployed to DEV as version 1 (gany_dev and development aliases); API Gateway DEV deployment idf2yr adds the authenticated settings route and OPTIONS. Production was not deployed. Trigger execution workers still require the separate rollout below. No live messages or organization settings were changed during verification. Rollback metadata and deployment inputs are under artifacts/sms-trigger-deployment.

## Scope

Send SMS has One Time / Schedule / Trigger tabs. Trigger settings are persisted separately from Email as `OrganizationSettings.trigger_sms_settings`. Each enabled type stores a named SMS template snapshot; later browser-local template edits do not silently change active automations. Selecting no types disables all SMS triggers. Current SMS templates are browser-local, but saved trigger snapshots are server-side.

20 implemented Email event/criteria paths are connected: anniversary, birthday, donation_lapsed, holiday_greeting, large_donation, pledge_lapsed, pledge_lapsed_urgent, pledge_reminder, recurring_renewal, new_year; opening/closing campaign, event, auction, raffle, and store.

By user decision, seven catalog entries remain unavailable: open_account, close_account, recurring_created, sponsorship_created, open_class, close_class, class_over. The API rejects activation; the UI explains why.

Date/criteria processing reuses Email's matched email identities to find CRM contacts (phone-only contacts without a matching Email identity are not newly inferred). Resource closings and raffle openings use Email's payer audience; other supported resource openings use all CRM contacts. SMS eligibility, current consent, canonical phone deduplication, subscription access, and credits are checked on execution. Messages enter the existing persisted SMS outbox and queue.

Stable message identities include environment/tenant scope, trigger, occurrence and canonical phone. Date triggers use the provided date; platform triggers use resource ID, so the same trigger/resource is sent at most once. Reopening the same resource does not create a new SMS occurrence. Retrying a partially completed trigger can resume without recreating accepted SMS messages. Unknown provider outcomes retain the existing dispatch safeguards.

## Deployment

1. Build/publish new CRM Lambda projects `CRMAPIGetSmsTriggers/GetSmsTriggers.csproj` and `CRMAPISetSmsTriggers/SetSmsTriggers.csproj`. Handler names follow `ScanPay.Lambda.GetSmsTriggers::ScanPay.Lambda.GetSmsTriggers.Function::FunctionHandler` and the analogous Set handler.
2. Add authenticated GET and PUT `/organization/{organizationid}/crm/sms/trigger`. Reuse CRM caller/tenant authorization. Proxy integration must preserve requestContext and pathParameters. Non-proxy mapping must inject trusted `_crm_actor_id` from the authorizer subject and `_crm_tenant_id` from the path, set account_id to that tenant, and pass `sms_triggers` only for PUT; never copy identity hints from the HTTP body. Use the same alias/stage routing and CORS as Email triggers.
3. Rebuild and deploy the existing CRM date-trigger Lambdas (anniversary, birthday, donation lapsed, holiday greeting, large donation, new year, pledge lapsed, urgent pledge lapsed, pledge reminder, recurring renewal) and ProcessTriggerEvent with the changed CRMService, OrganizationModel, DataModel, and TextMessagingService assemblies. The event worker now requires the existing SMS provider configuration, SMS queue access, and TextMessage/consent/subscription table permissions used by the SMS API. Preserve its existing Email permissions.
4. Confirm the existing daily trigger orchestration and platform event producers invoke these workers, and observe failures/retries. SMS dispatch occurs before the corresponding Email trigger processing, so an SMS execution failure fails that worker invocation and requires its existing retry handling.
5. Deploy the frontend after DEV endpoint verification. Until endpoints exist, the Trigger panel reports load failure and Save stays disabled.

No new table is introduced. Organization settings updates use the existing Email read/update contract; concurrent unrelated settings writes have the same existing last-writer behavior.

## Local validation

- `dotnet run --project tests/SmsTriggerChecks/SmsTriggerChecks.csproj`: catalog, validation, personalization, urgent pledge mapping, message identity scope, unverified caller rejection; builds both new handlers.
- `dotnet run --project tests/TextMessagingChecks/TextMessagingChecks.csproj -- --routing-only`: existing billing, consent, queue, delivery and attribution checks.
- Frontend focused SMS suite plus Angular compilation and shared UI checks.

Before live activation: authenticated GET/PUT/read-back, all-disable and reload, supported date and platform events, opt-out and insufficient-credit execution, retry/duplicate handling against the real DEV database, desktop/mobile UI review, and queue/provider delivery status verification. Automated local tests do not establish deployed event schedules, IAM, database concurrency, or provider delivery.
