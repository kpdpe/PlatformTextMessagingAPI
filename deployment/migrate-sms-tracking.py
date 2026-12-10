"""Add indexes and backfill SMS tracking keys while producers/workers are paused.

Defaults to a read-only plan. Requires boto3. Never sends SMS or mutates payments.
Existing untagged messages must be assigned an app/runway by an operator first.
"""
import argparse
from collections import defaultdict
import boto3


def scan(client, table):
    for page in client.get_paginator("scan").paginate(TableName=table):
        yield from page.get("Items", [])


def text(item, key):
    return item.get(key, {}).get("S", "").strip()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--profile", required=True)
    parser.add_argument("--region", required=True)
    parser.add_argument("--app", required=True)
    parser.add_argument("--runway", required=True)
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--writers-paused", action="store_true")
    args = parser.parse_args()
    if args.apply and not args.writers_paused:
        parser.error("Pause SMS producers, workers, scheduler and callbacks, then pass --writers-paused.")
    client = boto3.Session(profile_name=args.profile, region_name=args.region).client("dynamodb")
    scope = lambda value: f"{args.app}:{args.runway}:{value}"
    messages = list(scan(client, "TextMessage"))
    missing = sum(not text(row, "AppName") or not text(row, "Runway") for row in messages)
    if missing:
        raise RuntimeError(f"{missing} messages lack environment tags. Resolve these before migration.")
    selected = [row for row in messages if text(row, "AppName") == args.app and text(row, "Runway") == args.runway]
    print(f"{'APPLY' if args.apply else 'PLAN'}: {len(selected)} SMS rows in {args.app}/{args.runway}")
    batches = defaultdict(list)
    for row in selected:
        message_id = text(row, "MessageID")
        batch_id = text(row, "BatchID")
        status = text(row, "Status")
        updates = {"AccountScopeKey": scope(text(row, "AccountID"))}
        if batch_id and batch_id != "null":
            updates["BatchScopeKey"] = scope(batch_id)
            batches[batch_id].append(row)
        campaign_id = text(row, "TextMessageCampaignID")
        if campaign_id and campaign_id != "null":
            updates["CampaignScopeKey"] = scope(campaign_id)
        provider_id = text(row, "ProviderMessageID")
        if provider_id and provider_id != "null":
            updates["ProviderScopeKey"] = scope(text(row, "Provider") + ":" + provider_id)
        if status in ("queued", "scheduled"):
            updates["DispatchScopeKey"] = scope("pending")
        if args.apply:
            client.update_item(TableName="TextMessage", Key={"MessageID": {"S": message_id}},
                UpdateExpression="SET " + ", ".join(f"{key} = :v{n}" for n, key in enumerate(updates)),
                ConditionExpression="AppName = :app AND Runway = :runway",
                ExpressionAttributeValues={**{f":v{n}": {"S": value} for n, value in enumerate(updates.values())}, ":app": {"S": args.app}, ":runway": {"S": args.runway}})
    for batch_id, rows in batches.items():
        counts = {
            "QueuedCount": sum(text(row, "Status") == "queued" for row in rows),
            "ScheduledCount": sum(text(row, "Status") == "scheduled" for row in rows),
            "SendingCount": sum(text(row, "Status") == "sending" for row in rows),
            "SentCount": sum(bool(text(row, "SentAtUtc")) for row in rows),
            "FailedCount": sum(text(row, "Status") == "failed" and not text(row, "SentAtUtc") for row in rows),
            "DeliveredCount": sum(text(row, "Status") == "delivered" for row in rows),
            "DeliveryFailedCount": sum(text(row, "Status") == "failed" and bool(text(row, "SentAtUtc")) for row in rows),
            "CanceledCount": sum(text(row, "Status") == "canceled" for row in rows),
        }
        if args.apply:
            accounts = {text(row, "AccountID") for row in rows}
            if len(accounts) != 1:
                raise RuntimeError("A batch contains messages from multiple accounts; reconcile it before migration.")
            pending = counts["QueuedCount"] + counts["ScheduledCount"] + counts["SendingCount"]
            status = ("sending" if counts["SendingCount"] else "queued" if counts["QueuedCount"] else "scheduled") if pending else (
                "failed" if counts["FailedCount"] else "canceled" if counts["CanceledCount"] == len(rows) else "sent")
            values = {f":v{n}": {"N": str(value)} for n, value in enumerate(counts.values())}
            values.update({":app": {"S": args.app}, ":runway": {"S": args.runway}, ":account": {"S": next(iter(accounts))}, ":status": {"S": status}})
            client.update_item(TableName="TextMessageBatch", Key={"BatchID": {"S": batch_id}},
                ConditionExpression="attribute_exists(BatchID) AND AccountID = :account",
                UpdateExpression="SET AppName = :app, Runway = :runway, #status = :status, " + ", ".join(f"{key} = :v{n}" for n, key in enumerate(counts)),
                ExpressionAttributeNames={"#status": "Status"}, ExpressionAttributeValues=values)
    indexes = [("TextMessage", key, "CreateDate") for key in ("AccountScopeKey", "BatchScopeKey", "CampaignScopeKey", "DispatchScopeKey", "ProviderScopeKey")]
    indexes.append(("TransactionAmount", "SmsMessageID", None))
    indexes.append(("TransactionAmount", "SmsAccountScopeKey", "CreateDate"))
    indexes.append(("TextMessageConsent", "AccountID", None))
    for table, key, sort in indexes:
        definition = client.describe_table(TableName=table)["Table"]
        name = key + "-index"
        if any(index["IndexName"] == name for index in definition.get("GlobalSecondaryIndexes", [])):
            continue
        print(f"Add {table}/{name}")
        if args.apply:
            schema = [{"AttributeName": key, "KeyType": "HASH"}]
            attributes = [{"AttributeName": key, "AttributeType": "S"}]
            if sort:
                schema.append({"AttributeName": sort, "KeyType": "RANGE"})
                attributes.append({"AttributeName": sort, "AttributeType": "S"})
            index = {"IndexName": name, "KeySchema": schema, "Projection": {"ProjectionType": "ALL"}}
            if definition.get("BillingModeSummary", {}).get("BillingMode") != "PAY_PER_REQUEST":
                index["ProvisionedThroughput"] = {"ReadCapacityUnits": 5, "WriteCapacityUnits": 5}
            client.update_table(TableName=table, AttributeDefinitions=attributes, GlobalSecondaryIndexUpdates=[{"Create": index}])
            client.get_waiter("table_exists").wait(TableName=table)
            # table_exists does not guarantee GSI readiness. Poll the index before the next change.
            import time
            for attempt in range(240):
                state = client.describe_table(TableName=table)["Table"]
                if state["TableStatus"] == "ACTIVE" and all(index["IndexStatus"] == "ACTIVE" for index in state.get("GlobalSecondaryIndexes", [])):
                    break
                time.sleep(15)
            else:
                raise RuntimeError(f"Timed out waiting for {name}; rerun after it becomes ACTIVE.")
    print("Migration complete. Historical engagement is not fabricated. Reconcile legacy consent separately before enabling sends.")


if __name__ == "__main__":
    main()
