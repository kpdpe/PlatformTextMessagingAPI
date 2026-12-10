# Bulk SMS request mapping

The REST API's non-proxy POST integration must forward preview, audience, and
message fields. The old mapping forwarded only `account_id` and `messages`, so
audience previews reached the send operation and failed with `messages is required.`

Use `bulk-text-messages-request.vtl` as the `application/json` request template
for `/organization/{organizationid}/text-messages/bulk`. It forwards only the
supported bulk fields and derives `account_id` from the organization path parameter.
Caller-supplied identity and system controls are not copied from the body.
Existing `messages` arrays remain supported. Omitted fields retain model defaults.

To prepare the API Gateway update from this repository root:

```powershell
$template = Get-Content deployment/bulk-text-messages-request.vtl -Raw
$patch = @(@{
    op = 'replace'
    path = '/requestTemplates/application~1json'
    value = $template
})
$patchFile = Join-Path $env:TEMP 'bulk-mapping-patch.json'
[System.IO.File]::WriteAllText($patchFile, (ConvertTo-Json -InputObject $patch -Depth 4))
aws apigateway update-integration --rest-api-id 6op50ujgu6 --resource-id maxqof --http-method POST --region us-east-1 --patch-operations "file://$patchFile"
```

Test with API Gateway `test-invoke-method`, setting `runwayAlias=gany_dev` and
using the following body with the organization's resource path:

```json
{
  "preview_only": true,
  "country_code": "US",
  "group_type": "all",
  "body": "Exciting news, test! Thanks to donors like you,  has reached 75% of our goal. See the latest impact:"
}
```

Expect HTTP 200 with `recipient_summary`, `credits_per_recipient`, and
`estimated_credits`; recipient counts depend on current organization data.
Preview does not enqueue messages. Do not remove `preview_only` when testing
against real organization data.

Deploy the REST API to the intended stage after verification. API Gateway
deployments snapshot the whole REST API, so review any other pending changes
before creating a deployment. Lambda publication is not required for this fix.

On 2026-10-26, the supplied organization's preview returned 54 selected contacts,
1 eligible recipient, and 1 estimated credit using Lambda version 17. The fix
targets the `dev` stage; production promotion is separate.
