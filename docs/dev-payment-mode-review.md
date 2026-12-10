# DEV payment-mode review — November 9, 2026

DEV is already configured for Stripe test payments. No payment configuration was changed.

## Verified

- `AppConfig` record `AppName=gany`, `Environment=dev`: processing enabled and card processor set to Stripe.
- Encrypted Stripe credentials for `ach`, `charge_card`, `na` and `crypto` were checked without printing keys. Secret and publishable keys are test-mode keys.
- Read-only Stripe balance requests using each configured secret returned `livemode=false`.
- Configured publishable keys match the local Web2.0 DEV environment.
- The deployed `stage.givenow.gogiveanywhere.com` main bundle uses `https://api.gogiveanywhere.com/dev` and the same verified test publishable key. No live publishable key was found in that main bundle.
- Enabled test webhook endpoints include the DEV verified Stripe webhook and the existing DEV Stripe webhook. No webhook configuration was modified.
- The authenticated HurttDemo organization exposes General Fund through Offering `80982d62-07e9-4c3a-a9d3-cff45891c001`, owned by organization `1d3a11d5-ece9-4a24-ab3a-1b601fa15861`. Its staged checkout rendered the donation form successfully.

The review used only configuration reads, decryption, read-only Stripe calls and browser page loads. No SMS, payment intent, donation, charge or sender/signature mutation was performed.

## Remaining SMS acceptance-test dependency

General Fund is stored as an `Offering`, not a `Campaign`. Current SMS tracking validates `resource_type=campaign` against the Campaign table, and the selector lists regular campaigns. General Fund cannot be substituted into that contract or associated with a different campaign merely to pass validation.

The user selected General Fund support for both DEV and PROD. The implementation
now supports Offering ownership, payment attribution and checkout click capture.
See [General Fund rollout](sms-general-fund-rollout.md) for validation and deployment
status. The test SMS must wait until the backend and hosted checkout updates are deployed.

## Repeatable checks

`deployment/verify-dev-stripe-mode.ps1` verifies encrypted DEV credentials and Stripe test mode without logging keys or making payments. `deployment/review-dev-payment-mode.ps1` provides a redacted configuration review. Neither script writes payment configuration.

Stripe documents that test payments must use test API keys throughout the flow: https://docs.stripe.com/testing. Use a Stripe test payment method for the eventual controlled acceptance test; no real card is needed.
