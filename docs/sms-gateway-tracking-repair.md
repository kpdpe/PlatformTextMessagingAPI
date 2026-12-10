# SMS Gateway and DEV sender repair — November 9, 2026

Completed in AWS account 145505076425, us-east-1, using the default deployment profile.

## API Gateway

REST API `6op50ujgu6`, stages DEV and PROD, now use deployment `j6i410` (previously `09n82s`). Only three POST request templates changed:

- `/organization/{organizationid}/text-messages`
- `/organization/{organizationid}/text-messages/scheduled`
- `/organization/{organizationid}/text-messages/bulk`

Single and scheduled requests now forward preview, campaign/resource association, destination, country, sender, scheduling and idempotency fields. Bulk requests additionally forward `idempotency_key`. Account scope still comes from the organization path; client-supplied account IDs are not copied. Existing authorization, integrations, responses, stage variables and throttles were preserved.

The complete undeployed API matched both live stages before editing. The prepared and deployed OpenAPI snapshots were compared against the originals after substituting only these three template values. Temporary audit stages were removed.

## DEV sender failure

The sender route referenced `scanpay_sms_senders`, but the function was missing entirely, not merely missing a permission or alias. Restored the existing standalone `CRMAPISmsSenders/SmsSenders.csproj` implementation from current source, using .NET 10 and the existing execution role/VPC configuration. Published version `2`, created `gany_dev`, and granted API Gateway invocation for the DEV sender GET/POST/DELETE routes only. No PROD sender alias was created.

The restored handler retains CRM actor/tenant authorization. Its read-only organization lookup succeeded, and the authenticated DEV composer loaded the sender field without the prior Internal server error. No signatures were added or deleted.

## Verification

All six API Gateway test invocations passed: single, scheduled and bulk previews against both DEV and PROD aliases. They forwarded retry keys and campaign IDs and returned the correct environment-specific tracking redirect. Requests contained no recipient phone/contact; bulk previews used an empty group list. No SMS dispatch, schedule, click, donation or payment was created.

These checks verify request mapping and preview behavior, not a paid end-to-end send-to-donation journey. That controlled acceptance test remains separate.

## Reproduction and rollback

Source templates are in `deployment/text-message-request.vtl` and `deployment/bulk-text-messages-request.vtl`. Preparation, scope verification, promotion and smoke-test scripts are alongside them. Backups, build output, export comparisons, function hashes and deployment records are in `artifacts/gateway-tracking-fix`.

For a gateway rollback, update each affected stage's `/deploymentId` to `09n82s`. This restores the old dropped-field behavior, so tracked frontend sending should be withheld during rollback. The restored sender Lambda is independent of the mapping deployment and need not be removed for a gateway rollback.
