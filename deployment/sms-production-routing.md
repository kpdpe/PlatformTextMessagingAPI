# Production SMS routing

Configured on October 26, 2026 (America/Los_Angeles), AWS account `145505076425`, region `us-east-1`.

- Configuration set: `GGA-PROD-CRM`
- CloudFormation stack: `giveanywhere-sms-delivery-prod`, from `sms-delivery-events.json`
- Event destination: `crm-prod-delivery`, enabled for `TEXT_ALL`
- SNS topic: `arn:aws:sns:us-east-1:145505076425:giveanywhere-sms-delivery-prod-Topic-SRARUUQxWH5H`
- Subscriber: `scanpay_process_delivery_events:gany_prod`
- Failure queue: `arn:aws:sqs:us-east-1:145505076425:giveanywhere-sms-delivery-prod-DeadLetterQueue-aebx6W84niQk`
- Lambda async retries: 2; maximum event age: 21600 seconds.

Production configuration-only versions (code hashes preserved):

| Function | Previous production version | New production version |
| --- | --- | --- |
| scanpay_process_delivery_events | 3 | 4 |
| scanpay_process_text_messages | 4 | 5 |
| scanpay_send_text_message | 14 | 15 |
| scanpay_schedule_text_message | 12 | 13 |
| scanpay_process_scheduled_text_messages | 4 | 5 |
| scanpay_send_bulk_text_messages | 18 | 20 |

The five send/schedule functions use `AWS_SMS_CONFIGURATION_SET=GGA-PROD-CRM`. The event processor uses the production topic in `AWS_SMS_EVENT_TOPIC_ARN`. DEV retains `GGA-DEV-CRM` and its own SNS subscription. The rollout restored each function's prior `$LATEST` environment after publishing; future releases must explicitly preserve environment-specific configuration rather than promoting a DEV-configured version to production.

Verified stack completion, production qualified settings, SNS subscription, invoke permission, retry/failure destination, and unchanged DEV aliases during the configuration rollout. No test SMS was sent. The template creates a failure-queue alarm without notification actions; operational notification wiring is not included.

`set-sms-production-config.ps1` performs guarded configuration-only publication, checking code/config compatibility and DEV alias preservation. Review current state before rerunning. Reverting production aliases to the previous versions would restore the known missing/misrouted configuration, so those versions are historical references, not a recommended rollback.

## Add-on eligibility fix promotion

The tested subscription initializer fix was subsequently promoted to production using `promote-sms-addon-fix.ps1`. Each DEV package was compared with its production package: only `ScanPay.Subscription.Model.dll` differed, and it matched the tested local build. The full production configuration was retained; DEV aliases and the original latest environments were preserved. No SMS was sent for verification.

| Function | Before fix | Production with fix |
| --- | --- | --- |
| scanpay_send_bulk_text_messages | 20 | 22 |
| scanpay_send_text_message | 15 | 17 |
| scanpay_schedule_text_message | 13 | 15 |
| scanpay_process_text_messages | 5 | 7 |
| scanpay_process_scheduled_text_messages | 5 | 7 |

The production delivery processor remains at version 4. Its production SNS subscription and the enabled `crm-prod-delivery` destination remain unchanged.
