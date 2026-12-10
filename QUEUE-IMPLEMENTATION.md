# Email review and text messaging implementation

For the current delivery-event, consent, indexed history and donation-attribution implementation, see [SMS-TRACKING.md](SMS-TRACKING.md). Its rollout requirements supersede the earlier limitations below.

## CRM reference flow

* `CRMAPISendGroupEmails` validates the plan's CRM capability, sender/template and recipient count, checks allowance, and publishes a `ProcessGroupEmails` envelope to the CRM queue.
* `QueueAPICRMBroker` dispatches that envelope to `scanpay_process_group_emails`. `CRMAPIProcessGroupEmails` resolves recipients, checks allowance again, sends messages, updates email usage and writes a `CRMSentEmail` batch record. Scheduled processing also updates schedule status.
* `CRMAPIProcessScheduledEmails` invokes `CRMManager.ProcessScheduledNotificationsAsync`, which finds notifications for the UTC date and queues group-email requests.
* `CRMAPIGetSentEmails` reads sent history for the organization, optionally filtering by month/type. Its month-plus-type branch calls `Add` on a null list; month-only filtering is ignored. These CRM handlers were reviewed, not modified.

Other reference limitations: usage checks compare the requested amount to the balance **after** subtraction (rejecting valid requests above half the balance); activity creation originally returned null on first use; email usage writes cannot persist a zero remaining balance because the generic updater treats zero as “unchanged.” Group counts can include duplicates or skipped recipients. The text implementation does not copy these accounting behaviors.

## Text behavior

The single-send and bulk-send Lambda handlers retain their request/response models; their shared service now persists a durable queued message and publishes its ID to SQS instead of sending inline. History continues through `GetTextMessage` and `GetTextMessages`. Single responses contain `queued`; bulk responses contain `queued`, `QueuedCount`, and initially zero sent/failed counts. The processor updates the stored messages and batch counters as delivery attempts finish.

Bulk requests are fully validated, including aggregate credits, before the batch and recipients are persisted in multiple bounded transactions. Requests can exceed 99 recipients while retaining one batch ID. Dispatch is blocked until every recipient is stored; interrupted intake remains in preparing status for operator inspection. Deploy the updated workers and scheduler before enabling this intake path. Publishing failures leave a durable queued record for the scheduled dispatcher to recover.

`TextMessagingAPIProcessTextMessages` accepts `{ "message_id": "..." }` from `QueueAPICRMBroker`. Producers publish the standard `QueuePayload` envelope with `payload_type=process_text_messages`, application/runway routing, and the serialized message ID in `payload_data`. The shared `PayloadType` enum registers this new type separately from the legacy `text_message` notification contract.

The default destination is the existing `ProcessCRM` queue from shared queue settings, following the group-email flow. `TEXT_MESSAGING_QUEUE_URL` is an optional override and must point to a queue consumed by CRMBroker. The processor is invoked synchronously through `QueueManager` using the development or application/runway alias. It is no longer an SQS event handler; do not attach it directly to SQS.

CRMBroker now lets dispatch exceptions escape instead of converting them into API response bodies. SQS retries the entire failed batch using its existing redrive policy; configure batch size one to avoid replaying unrelated email messages when a text dispatch fails. The worker's atomic claim continues to prevent duplicate SMS sends. Existing valid CRM email routes remain unchanged.

`TextMessagingAPIProcessScheduledTextMessages` runs each minute and publishes due scheduled messages plus queued records older than five minutes. Only records matching the invoked application/runway are dispatched. Scheduled records remain cancelable until a worker atomically claims them. Existing untagged scheduled records must be reviewed and populated with the correct `AppName` and `Runway` before dispatch.
The worker rechecks the plan balance at send time. A DynamoDB transaction both changes the message to `sending` and debits credits, conditional on the original message state and sufficient balance. Duplicate deliveries and concurrent requests cannot debit a balance twice or make it negative. Credits are spent in the month of processing, not scheduling; enqueue checks do not reserve future credits. Queued work that fails a send-time allowance check remains queued for retry when credits become available. Scheduled and queued cancellations/duplicate deliveries do not consume credits.

Credit estimates use GSM-7 septets (extension characters count twice), or UTF-16 code units, including surrogate pairs. Single-part limits are 160/70; multipart limits are 153/67. See [AWS SMS character limits](https://docs.aws.amazon.com/sms-voice/latest/userguide/sms-limitations-character.html). The estimate is persisted as `SegmentCount`; this is not a provider billing reconciliation system.

Definite provider failure results refund the reservation and increment the batch failure count in the same transaction that records failure. Transport exceptions and an interrupted worker after claim leave `sending` and retain the reservation. Such messages go through retries to the DLQ without resending. Operators must reconcile these with the provider before manually changing state or refunding; do not blindly reset them to queued. A crash after provider success but before persistence cannot be resolved automatically without provider idempotency/reconciliation support.

The existing `TextMessagingConsentService.EnsureCanSendAsync` is still a placeholder. Enqueue and processing both call it, but implementing consent lookup remains separate work. The existing scheduler/history table scans also remain a scaling limitation; a due-time/status index would be needed for large volumes.

## Shared PlatformLibrary changes

Deploy/build the sibling `PlatformLibrary` changes with these lambdas:

* Persist/map SMS remaining, used, and purchased add-on credits in monthly subscription activity.
* Reset monthly SMS allowance/usage on rollover and correctly select the previous month.
* Reload activity after creation and correct email/SMS allowance subtraction comparisons.
* Create new organization/month activity rows under a deterministic key with conditional creation and strongly consistent lookup. Existing legacy rows remain readable. Concurrent initialization does not overwrite a used balance.
* Apply the previously unhandled SMSCredits add-on with atomic credit increments.
* Add `AppName` and `Runway` to text records for dispatch isolation.

Legacy activity rows without SMS fields initialize their remaining balance from the plan. This cannot reconstruct historical SMS usage or previously ignored add-on purchases. Reconcile those balances before enabling sending for existing organizations. Existing duplicate legacy monthly activity rows should also be reconciled; deterministic creation prevents new duplicates, not historic ones.

## Deployment and batch scripts

No AWS resources were deployed by these changes. Both new text Lambda projects are registered in the solution and `lambda-runner.json`:

* `TextMessagingAPIProcessTextMessages` / `scanpay_process_text_messages`
* `TextMessagingAPIProcessScheduledTextMessages` / `scanpay_process_scheduled_text_messages`

No `.bat` edits are necessary. `build-all-lambdas.bat` and `publish-all-lambdas.bat` use this inventory; both list 11 lambdas. `deploy-all-lambdas.bat` promotes the exact versions in the selected release manifest, so use a newly published release containing the new functions. Old releases do not acquire new lambdas automatically.

1. Provision the two new AWS functions and their application/runway aliases from the project defaults before the first publish. The release publisher calls `get-function` and updates existing functions; it does not create missing functions. Preserve existing environment variables, VPC, IAM, and provider/pool configuration. The text worker requires SMS provider configuration.
2. Build/publish the updated `PlatformLibrary`, text API lambdas, and `QueueAPICRMBroker` together. Deploy the processor aliases and broker before enabling the new producers. CRMBroker needs `lambda:InvokeFunction` permission for the text processor aliases. Existing alias routing is retained.
3. Use the existing `ProcessCRM` queue settings. If `TEXT_MESSAGING_QUEUE_URL` was set for the earlier direct-SQS implementation, remove it or repoint it to the CRM broker's queue. Remove any direct SQS-to-text-worker event source mapping; the worker now accepts an unwrapped message-ID request.
4. Apply `deployment/text-messaging-queue.yaml` for the one-minute EventBridge schedule using the qualified scheduler alias ARN. The template deliberately reuses existing CRM queue/broker infrastructure and creates no queue or second consumer.
5. Give producers and the scheduler `sqs:SendMessage` on the CRM queue. Retain the broker's SQS receive/delete/get-attributes permissions and DLQ/redrive configuration. Set the broker timeout above the text processor timeout plus invocation overhead and the queue visibility timeout to at least six times the broker timeout. Batch size one avoids replay of unrelated legacy email work on text failures.
6. Grant relevant roles DynamoDB `GetItem`, `PutItem`, `UpdateItem`, `Scan`, and `Query` (including subscription indexes) for `TextMessage`, `TextMessageBatch`, `SubscriptionActivity`, and existing plan/account dependencies. Transactions authorize their constituent item actions.
7. Reconcile legacy SMS balances and scheduled record environment fields. Exercise staging sends, cancellation, scheduled delivery, exhausted allowance, provider errors, and month rollover. Monitor the CRM DLQ and reconcile uncertain `sending` records before replay.

The release scripts deploy code/versions and aliases; they do not provision queues, schedules, execution-role permissions, or configuration changes.
## Local verification

Run `dotnet build TextMessagingAPIService.sln`.

The regression harness uses a disposable **local** DynamoDB server on loopback port 18000 with fake credentials. It tests encoding/allowance boundaries, persistence mappings, concurrent debits, duplicate deliveries, exact-balance spending, transaction rollback, and cancellation races.

```powershell
docker run --detach --rm --name text-messaging-tests --publish 127.0.0.1:18000:8000 amazon/dynamodb-local:latest -jar DynamoDBLocal.jar -inMemory -sharedDb
dotnet run --project tests/TextMessagingChecks/TextMessagingChecks.csproj
docker stop text-messaging-tests
```

The harness recreates its tables in that local instance. It does not send SMS or access an AWS account.

Broker routing checks can also run without Docker: `dotnet run --project tests/TextMessagingChecks/TextMessagingChecks.csproj -- --routing-only`. They cover envelope serialization, processor routing, preserved email routing, and propagation of worker failures for SQS retry.
