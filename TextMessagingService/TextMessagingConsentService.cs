using Amazon.Lambda.Core;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using System;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using Amazon.DynamoDBv2.Model;
using Amazon.DynamoDBv2.DocumentModel;
using Newtonsoft.Json;
using System.Collections.Generic;
using System.Linq;
using ScanPay.Utility.Model.AWS;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService
{
    public class TextMessagingConsentService
    {
        public async Task<TextMessageConsentDb> RecordOptInAsync(
            string accountID,
            RecordTextMessageConsentRequest request,
            ILambdaContext context)
        {
            return await RecordConsentAsync(
                accountID,
                request,
                TextMessageConsentStatus.OptedIn,
                context);
        }

        public async Task<TextMessageConsentDb> RecordOptOutAsync(
            string accountID,
            RecordTextMessageConsentRequest request,
            ILambdaContext context)
        {
            return await RecordConsentAsync(
                accountID,
                request,
                TextMessageConsentStatus.OptedOut,
                context);
        }

        public async Task EnsureCanSendAsync(
            string accountID,
            SendTextMessageRequest request,
            ILambdaContext context)
        {
            if (FormatValue.EmptyValue(accountID))
            {
                throw ResponseStatusFactory.BadRequest(
                    "Account ID is required.");
            }

            if (FormatValue.EmptyValue(request.ToPhoneNumber))
            {
                throw ResponseStatusFactory.BadRequest(
                    "to_phone_number is required.");
            }

            string phone;
            try
            {
                phone = PhoneNumberNormalizer.ToE164(request.ToPhoneNumber, request.CountryCode);
            }
            catch (ArgumentException)
            {
                // Invalid destinations are definite rejections, before consent reads,
                // credit reservation or queueing. Do not leak a raw Lambda exception.
                throw ResponseStatusFactory.BadRequest(
                    "Invalid phone number. Provide a valid phone number and country code.");
            }
            var current = await ReadCurrentConsentAsync(accountID, phone, request.CountryCode, context);
            if (!AllowsConsent(current, !string.IsNullOrWhiteSpace(request.ContactID)))
                throw ResponseStatusFactory.BadRequest("Recipient has not opted in to SMS at this destination.");

            if (!string.IsNullOrWhiteSpace(request.ContactID))
            {
                var dbContact = await DbCRUD<DonorContactDb>.ReadAsync(request.ContactID, context);
                if (dbContact == null || dbContact.OrganizationID != accountID)
                    throw ResponseStatusFactory.BadRequest("Contact does not belong to this account.");
                var contact = ScanPay.CRM.Model.CRMOperation.DonorContactFromDb(dbContact, context);
                var destination = RecipientEligibility.Destination(contact, "sms", request.CountryCode);
                if (destination == null || destination != PhoneNumberNormalizer.ToE164(request.ToPhoneNumber, request.CountryCode))
                    throw ResponseStatusFactory.BadRequest("Contact is not eligible for SMS at this destination.");
            }

        }

        private static async Task<TextMessageConsentDb> RecordConsentAsync(
            string accountID,
            RecordTextMessageConsentRequest request,
            string status,
            ILambdaContext context)
        {
            if (FormatValue.EmptyValue(accountID))
            {
                throw ResponseStatusFactory.BadRequest(
                    "Account ID is required.");
            }

            if (FormatValue.EmptyValue(request.PhoneNumber))
            {
                throw ResponseStatusFactory.BadRequest(
                    "phone_number is required.");
            }

            accountID = await ScanPay.Account.Model.BaseAccount.ConvertStaffToOrganizationAsync(accountID, context);

            if (!string.IsNullOrWhiteSpace(request.ContactID))
            {
                var contact = await DbCRUD<DonorContactDb>.ReadAsync(request.ContactID, context);
                if (contact == null || contact.OrganizationID != accountID ||
                    PhoneNumberNormalizer.ToE164(contact.Phone, request.CountryCode) != PhoneNumberNormalizer.ToE164(request.PhoneNumber, request.CountryCode))
                    throw ResponseStatusFactory.BadRequest("Consent contact and phone must belong to this account.");
            }

            var consent =
                new TextMessageConsentDb
                {
                    AppName = AWSBaseClass.GetAliasApp(context),
                    Runway = AWSBaseClass.GetAlias(context),
                    ConsentID =
                        FormatValue.NewID(),

                    AccountID =
                        accountID,

                    ContactID =
                        request.ContactID,

                    PhoneNumber =
                        PhoneNumberNormalizer.ToE164(request.PhoneNumber, request.CountryCode),

                    Status =
                        status,

                    Source =
                        request.Source,

                    CreateDate =
                        DefaultValue.UtcNow(),

                    LastUpdate =
                        DefaultValue.UtcNow()
                };

            await DbCRUD<TextMessageConsentDb>.CreateAsync(
                consent,
                context);

            // Keep append-only evidence and a strongly readable account/phone consent record.
            consent.ConsentID = CurrentConsentID(accountID, consent.PhoneNumber, context);
            using var client = DbCRUD<TextMessageConsentDb>.DBClient(context);
            var item = Document.FromJson(JsonConvert.SerializeObject(consent)).ToAttributeMap();
            try
            {
                await client.PutItemAsync(new PutItemRequest
                {
                    TableName = "TextMessageConsent", Item = item,
                    ConditionExpression = "attribute_not_exists(ConsentID) OR LastUpdate < :time",
                    ExpressionAttributeValues = new() { [":time"] = item["LastUpdate"] }
                });
            }
            catch (ConditionalCheckFailedException)
            {
                return await DbCRUD<TextMessageConsentDb>.ReadConsistentAsync(consent.ConsentID, context);
            }
            if (!string.IsNullOrWhiteSpace(request.ContactID))
                await DbCRUD<DonorContactDb>.UpdateAsync(request.ContactID, context, put: () => new DonorContactDb
                {
                    SMSOptIn = status == TextMessageConsentStatus.OptedIn,
                    LastUpdateSMSOptin = DateTime.UtcNow
                });

            Logger.LogLine(
                $"Text message consent recorded. " +
                $"accountID='{accountID}', " +
                $"contactID='{request.ContactID}', " +
                $"status='{status}', " +
                $"phoneSuffix='{GetPhoneSuffix(request.PhoneNumber)}'",
                context);

            return consent;
        }

        private static string GetPhoneSuffix(
            string phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(phoneNumber))
            {
                return string.Empty;
            }

            string normalized =
                phoneNumber.Trim();

            return normalized.Length <= 4
                ? normalized
                : normalized[^4..];
        }

        public static string CurrentConsentID(string accountID, string phone, ILambdaContext context) =>
            "current:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(TextMessageStore.Scope(context, accountID) + ":" + phone))).ToLowerInvariant();

        public static bool AllowsConsent(TextMessageConsentDb? current, bool hasContact) =>
            current?.Status != TextMessageConsentStatus.OptedOut &&
            (hasContact || current?.Status == TextMessageConsentStatus.OptedIn);

        public async Task<bool> AllowsDestinationAsync(string accountID, string phone, string countryCode, ILambdaContext context) =>
            AllowsConsent(await ReadCurrentConsentAsync(accountID, phone, countryCode, context), true);

        private static async Task<TextMessageConsentDb?> ReadCurrentConsentAsync(string accountID, string phone, string countryCode, ILambdaContext context)
        {
            var current = await DbCRUD<TextMessageConsentDb>.ReadConsistentAsync(CurrentConsentID(accountID, phone, context), context);
            if (current != null) return current;
            // Legacy consent evidence used random IDs. Respect it until the first new
            // account/phone update creates the strongly consistent current record.
            var history = new List<TextMessageConsentDb>();
            await foreach (var entry in DbCRUD<TextMessageConsentDb>.QueryAsync(TextMessageStore.Query("TextMessageConsent", "AccountID", accountID), context))
            {
                if (entry.ConsentID.StartsWith("current:", StringComparison.Ordinal)) continue;
                if ((!string.IsNullOrWhiteSpace(entry.AppName) && entry.AppName != AWSBaseClass.GetAliasApp(context)) ||
                    (!string.IsNullOrWhiteSpace(entry.Runway) && entry.Runway != AWSBaseClass.GetAlias(context))) continue;
                try
                {
                    if (PhoneNumberNormalizer.ToE164(entry.PhoneNumber, countryCode) == phone) history.Add(entry);
                }
                catch (ArgumentException) { }
            }
            return history.OrderByDescending(entry => entry.LastUpdate).ThenBy(entry => entry.Status == TextMessageConsentStatus.OptedOut ? 0 : 1).FirstOrDefault();
        }
    }
}
