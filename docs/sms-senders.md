# SMS sender signatures

The From field is an optional literal signature, appended on a new line after recipient personalization. It never selects a sending number. Manage SMS Senders provides Add and Delete; lists are shared by organization and stored in OrganizationSettings.business_settings.sms_sender_signatures. Empty lists remain empty (no fabricated default senders).

GET /organization/{organizationid}/crm/sms/senders returns {senders: string[]}.
POST with {signature: string} adds a trimmed signature; DELETE with the same body removes it. Gateway maps the method to a trusted action (get/add/delete) for scanpay_sms_senders. CRM tenant authorization applies to every operation. Signatures are 1–100 characters on one line, duplicates compare case-insensitively, and lists allow up to 50 entries.

Previews, one-time payloads, scheduled payloads, SMS segment/credit estimates, and the 1600-character limit include the signature. Scheduled messages retain their saved text after a sender is deleted. Removing the selected signature clears From; a failed mutation preserves the current selection/list. Reusable templates remain unsigned so choosing a signature does not duplicate it.

Scope: One Time and Schedule composers. Trigger templates keep their independent saved message bodies and are not changed by sender-list edits.

Validation: 33 frontend SMS tests; 23 backend trigger/signature checks; Angular compilation; shared UI checks. Authenticated Add/Delete round-trip and desktop/mobile visual review remain live acceptance checks. Settings writes follow the platform's existing organization-settings update behavior.

DEV Lambda scanpay_sms_senders version 1 is active under gany_dev/development. API Gateway DEV deployment: 6vt44r. Deployment inputs and rollback stage snapshot are in artifacts/sms-sender-deployment. Production has not been changed.
