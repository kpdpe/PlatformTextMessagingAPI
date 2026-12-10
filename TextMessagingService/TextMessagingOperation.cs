using Amazon.Lambda.Core;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ScanPay.TextMessagingService
{
    public static class TextMessagingOperation
    {
        public static async Task<TextMessageResponse> SendTextMessageAsync(
            string accountID,
            SendTextMessageRequest request,
            ILambdaContext context)
        {
            TextMessagingService service =
                CreateService(
                    context);

            return new TextMessageResponse
            {
                TextMessage =
                    await service.SendTextMessageAsync(
                        accountID,
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessageBatchResponse>
            SendBulkTextMessagesAsync(
                string accountID,
                SendBulkTextMessagesRequest request,
                ILambdaContext context)
        {
            TextMessagingService service =
                CreateService(
                    context);

            return new TextMessageBatchResponse
            {
                Batch =
                    await service.SendBulkTextMessagesAsync(
                        accountID,
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessageResponse> ScheduleTextMessageAsync(
            string accountID,
            ScheduleTextMessageRequest request,
            ILambdaContext context)
        {
            TextMessagingService service =
                CreateService(
                    context);

            return new TextMessageResponse
            {
                TextMessage =
                    await service.ScheduleTextMessageAsync(
                        accountID,
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessageResponse> CancelTextMessageAsync(
            string accountID,
            CancelTextMessageRequest request,
            ILambdaContext context)
        {
            TextMessagingService service =
                CreateService(
                    context);

            return new TextMessageResponse
            {
                TextMessage =
                    await service.CancelTextMessageAsync(
                        accountID,
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessageResponse> GetTextMessageAsync(
            string accountID,
            GetTextMessageRequest request,
            ILambdaContext context)
        {
            TextMessagingService service =
                CreateService(
                    context);

            return new TextMessageResponse
            {
                TextMessage =
                    await service.GetTextMessageAsync(
                        accountID,
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessagesResponse> GetTextMessagesAsync(
            string accountID,
            GetTextMessagesRequest request,
            ILambdaContext context)
        {
            TextMessagingService service =
                CreateService(
                    context);

            return new TextMessagesResponse
            {
                Batch = await service.GetBatchAsync(accountID, request.BatchID, context),
                Messages =
                    await service.GetTextMessagesAsync(
                        accountID,
                        request,
                        context),
                NextToken = request.NextToken,

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessageConsentResponse> RecordOptInAsync(
            string accountID,
            RecordTextMessageConsentRequest request,
            ILambdaContext context)
        {
            var consentService =
                new TextMessagingConsentService();

            return new TextMessageConsentResponse
            {
                Consent =
                    await consentService.RecordOptInAsync(
                        accountID,
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessageConsentResponse> RecordOptOutAsync(
            string accountID,
            RecordTextMessageConsentRequest request,
            ILambdaContext context)
        {
            var consentService =
                new TextMessagingConsentService();

            return new TextMessageConsentResponse
            {
                Consent =
                    await consentService.RecordOptOutAsync(
                        accountID,
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        public static async Task<TextMessageResponse> ProcessWebhookAsync(
            TextMessageWebhookRequest request,
            ILambdaContext context)
        {
            TextMessagingService service =
                CreateService(
                    context);

            return new TextMessageResponse
            {
                TextMessage =
                    await service.ProcessWebhookAsync(
                        request,
                        context),

                Status =
                    "success",

                Code =
                    200
            };
        }

        private static TextMessagingService CreateService(
            ILambdaContext context)
        {
            return new TextMessagingService(
                TextMessageProviderFactory.Create(
                    context),
                new TextMessagingConsentService());
        }
    }
}
