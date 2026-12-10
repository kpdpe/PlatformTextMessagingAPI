# SMS operations deployment — 2026-11-09

Account 145505076425, us-east-1, profile default. Verification covers gany_dev and gany_prod.

## Completed

`giveanywhere-sms-insights-monitoring` is CREATE_COMPLETE. Two metric filters and two
notification-enabled alarms monitor InsightsFailures and ClickFailures in GiveAnywhere/SMS.
They cover all aliases sharing the two physical Lambda log groups. Notifications use the
existing subscribed `giveanywhere-operational-error-pipeline-alarms-prod` SNS topic.
The missing analytics log group was created. No synthetic error logs or test emails were sent.

Both deployed API stage exports contain /sms/l/{message_id}, /sms/clicks, and /sms/analytics.
The stages map to their respective gany_dev/gany_prod aliases. Invalid redirect IDs return
404 in both environments; unauthenticated analytics requests return 401. Click and redirect
routes are public; analytics uses the Cognito authorizer. No click event was fabricated.

Payment aliases in both environments resolve to the same deployed versions: one_time_pay
543, create_schedule_payment 183, process_schedule_pay 161, and add_donor_pledge 59.
Read-only inspection of their deployed assemblies found SMS ID accessors and attribution
validators; payment-service assemblies also contain SMS donation-amount writers. This
establishes code presence, not an end-to-end successful donation/refund test. No payment ran.

## Completed IAM deployment

After the administrator granted the deployment user the required IAM permissions, the failed
stack was deleted successfully. `giveanywhere-sms-insights-operations` was recreated with
CreateRolePolicies=true and CreateMonitoringResources=false; the creation waiter completed
successfully. Both inline policy documents were read back from DeployLambda and verified:

* `giveanywhere-sms-insights-operations-send-replay`: GetItem, PutItem, UpdateItem on TextMessageSendRequest.
* `giveanywhere-sms-insights-operations-cohort-read`: GetItem on TextMessage and Query on the
  AccountSentAt, click MessageID, and transaction SmsMessageID indexes.

The shared role serves both DEV and PROD. The separate monitoring stack remains CREATE_COMPLETE;
both alarms are OK with notification actions enabled. There is only one set of metric filters.
The initial IAM denial and failed rollback are resolved. No deployment-user permissions were
self-granted by the assistant; the administrator applied the grant.

## Baseline deployment gaps at monitoring completion

The later [SMS AppConfig rollout](sms-appconfig-rollout.md) addresses configuration
and storage separately. The observations below describe the state at completion
of the monitoring/IAM task, before that rollout.

* Both configuration sets (GGA-DEV-CRM/GGA-PROD-CRM) have enabled TEXT_ALL SNS destinations.
  Both topics subscribe their respective delivery processor aliases; PROD has the correct
  SNS invocation permission and separate failure queue.
* However, PROD delivery processor version 5 has AWS_SMS_EVENT_TOPIC_ARN set to the DEV
  topic. The handler checks this value and rejects a different topic. PROD callbacks therefore
  have a configuration mismatch even though the surrounding SNS wiring is deployed.
* Both dispatch-worker aliases lack AWS_SMS_CONFIGURATION_SET. The local provider requires it.
* TextMessageCampaign, TextMessageLink, TextMessageClick and TextMessageSendRequest are absent.
  TextMessageEvent exists. TransactionAmount has no SmsMessageID/SmsAccountScopeKey indexes.

Payment/delivery settings, Lambda aliases, database tables, and API stages were not changed
as part of this monitoring deployment. These baseline gaps require a separate configuration
and storage rollout before tracking can operate end to end.
