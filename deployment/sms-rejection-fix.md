# Stage SMS rejection fix — November 1, 2026

Stage is `https://stage.gogiveanywhere.com`, using API Gateway `6op50ujgu6`,
stage `dev`, and Lambda alias `gany_dev`.

## Root cause and correction

The stage frontend already contained the structured-error fix. Its downloaded
`main-Y7FENRXK.js` correctly handles Lambda `errorMessage` JSON containing
`Status` and `Message`. However, the single-send Lambda logs showed raw
`ArgumentException: Phone number is not valid. (Parameter 'phoneNumber')`
from `TextMessagingConsentService.EnsureCanSendAsync`. This raw exception has no
structured rejection status, so the frontend correctly fell back to its generic
unexpected-error message and uncertain-delivery warning.

Phone normalization now translates `ArgumentException` to a structured 400
before consent reads, credit reservation, persistence or queueing. The existing
detailed credit rejection is enforced through `SmsCredits.RequireAllowance`,
with regression checks for its status, required credits and available credits.
The credit balance and allowance rules are unchanged.

## Isolated deployment

`update-dev-sms-rejections.ps1` prepares immutable-version packages and updates
only the three `gany_dev` aliases. It verifies package/configuration hashes,
optimistic concurrency revisions, and unchanged production aliases. Only
`ScanPay.TextMessagingService.dll` and its symbols differ in each package.
Prepared packages, original packages and the version/hash manifest are retained
under `artifacts/sms-rejection-fix/`.

| Function | Previous DEV version | Updated DEV version | Unchanged PROD version |
| --- | --- | --- | --- |
| `scanpay_send_text_message` | 16 | 18 | 17 |
| `scanpay_send_bulk_text_messages` | 21 | 23 | 22 |
| `scanpay_schedule_text_message` | 14 | 16 | 15 |

Single and scheduled sends had older tracking/send implementations than bulk.
Portable-PDB document checksums identified their exact source baselines:

- `TextMessageTrackingService.cs`: commit `659bacbb1085a358c379928aca2a498f5eeaffe8`.
- `TextMessagingService.cs`: commit `04b01d80b375f71ea93f28a55e8cfbacd7de5d37`.

Those two files were retained in the isolated single/scheduled build. Bulk's
unchanged source files matched the checkout. Both builds use their respective
deployed dependency assemblies, with only `SmsCredits.cs`,
`TextMessageDispatchStore.cs`, and `TextMessagingConsentService.cs` changed.

## Verification

- 47 non-database backend regression checks passed in Release.
- 58 frontend tests passed using the Angular setup and TypeScript-first resolver.
  The generic Vitest configuration instead loads stale generated `.js` files;
  it is not a reliable verification command for this checkout.
- Each isolated service build passed 23 targeted checks against deployed dependencies.
- Serialized errors from each build were run through the actual downloaded stage
  frontend functions: all 12 contract cases preserve the specific error and
  classify it as a definite rejection. The original raw exception reproduces
  the generic message in those same functions.
- Live invalid-destination Lambda responses are saved alongside the manifest.
  Tests use a synthetic account and destination `123`; no SMS is sent or queued.
- An authenticated browser send and a live insufficient-credit account scenario
  are not part of this verification. Credit behavior is covered by the actual
  backend guard and deployed frontend contract tests without changing balances.

For the full checkout backend checks:

```powershell
dotnet run --project tests/TextMessagingChecks/TextMessagingChecks.csproj --configuration Release --no-restore -- --routing-only
```

For frontend checks from `E:/GiveAnywhere/WebApps/Web2.0`:

```powershell
node node_modules/vitest/vitest.mjs run src/app/core/api/api-response.spec.ts src/app/core/api/api-error.spec.ts src/app/features/crm/crm-outreach.service.spec.ts src/app/features/crm/sms-campaigns.component.spec.ts --config vitest.account-support.config.mjs
```

## Production promotion — November 1, 2026

Promoted on the user's explicit request using `promote-sms-rejection-fix.ps1`.
Preflight compared every package entry and verified that only the tested service
assembly and its symbols differed. The previous production service assemblies
also matched the corresponding pre-fix stage baselines.

| Function | Previous PROD version | Updated PROD version | Unchanged DEV version |
| --- | --- | --- | --- |
| `scanpay_send_text_message` | 17 | 19 | 18 |
| `scanpay_send_bulk_text_messages` | 22 | 24 | 23 |
| `scanpay_schedule_text_message` | 15 | 17 | 16 |

Each production version has the exact tested stage code hash and the previous
production configuration hash, including `GGA-PROD-CRM` routing. The script
restored the prior latest environment after publication and verified unchanged
DEV aliases. Release hashes and rollback versions are recorded in
`artifacts/sms-rejection-fix/production-update.json`.

`verify-prod-sms-rejections.ps1` checks the published production versions using
the impossible destination `123` and a synthetic account. These requests cannot
send or schedule an SMS and do not alter credit balances. Responses are retained
as `production-response-*.json` in the artifact directory.
