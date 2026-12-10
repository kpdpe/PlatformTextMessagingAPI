using Amazon.Lambda.Core;
using Amazon.PinpointSMSVoiceV2;
using Amazon.PinpointSMSVoiceV2.Model;
using ScanPay.Communication.Model;
using ScanPay.DataModel.Model;
using ScanPay.Utility.Model;
using System;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace ScanPay.TextMessagingService
{
    public class AwsSnsTextMessageProvider :
        ITextMessageProvider
    {
        private readonly IAmazonPinpointSMSVoiceV2 _client;
        private readonly ILambdaContext _context;

        private readonly string _poolID;
        private readonly string _configurationSet;

        public AwsSnsTextMessageProvider(ILambdaContext context)
            : this(context,
                new AmazonPinpointSMSVoiceV2Client())
        {
        }

        public AwsSnsTextMessageProvider(ILambdaContext context,
            IAmazonPinpointSMSVoiceV2 client)
        {
            _context =
                context
                ?? throw new ArgumentNullException(
                    nameof(context));

            _client =
                client
                ?? throw new ArgumentNullException(
                    nameof(client));

            var settings = SmsRuntimeSettings.Read(context);
            _poolID = settings.PoolID;
            _configurationSet = settings.ConfigurationSet;
        }

        public string ChannelType =>
            CommunicationChannelType.TextMessage;

        public bool IsConfigured =>
            FormatValue.NotEmptyValue(
                _poolID) && !string.IsNullOrWhiteSpace(_configurationSet);

        public async Task<TextMessageProviderResult> SendAsync(
            TextMessageDb message,
            ILambdaContext context)
        {
            if (message == null)
            {
                throw new ArgumentNullException(
                    nameof(message));
            }

            if (!IsConfigured)
            {
                return new TextMessageProviderResult
                {
                    Provider =
                        "AWS_SMS",

                    Status =
                        TextMessageStatus.Failed,

                    ErrorCode =
                        "MissingConfiguration",

                    ErrorMessage =
                        "The SMS origination pool and configuration-set must be configured in AppConfig."
                };
            }

            try
            {
                /*
                 * IMPORTANT:
                 *
                 * We no longer use SNS PublishRequest with
                 * PhoneNumber.
                 *
                 * AWS End User Messaging SMS allows us to specify
                 * the configured Pool ID as OriginationIdentity.
                 */
                var request =
                    new Amazon.PinpointSMSVoiceV2.Model.SendTextMessageRequest
                    {
                        DestinationPhoneNumber =
                            message.ToPhoneNumber,

                        MessageBody =
                            message.Body,

                        OriginationIdentity =
                            _poolID,
                        ConfigurationSetName = _configurationSet,
                        Context = new Dictionary<string, string>
                        {
                            ["message_id"] = message.MessageID,
                            ["app_name"] = message.AppName,
                            ["runway"] = message.Runway
                        }
                    };

                SendTextMessageResponse response =
                    await _client.SendTextMessageAsync(
                        request);

                return new TextMessageProviderResult
                {
                    Provider =
                        "AWS_SMS",

                    ProviderMessageID =
                        response.MessageId,

                    Status =
                        TextMessageStatus.Sent,

                    SegmentCount =
                        SmsCredits.Count(message.Body)
                };
            }
            catch (AmazonPinpointSMSVoiceV2Exception ex) when (
                ex.StatusCode == System.Net.HttpStatusCode.BadRequest ||
                ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                return new TextMessageProviderResult
                {
                    Provider = "AWS_SMS", Status = TextMessageStatus.Failed,
                    ErrorCode = ex.ErrorCode, ErrorMessage = ex.Message
                };
            }
            catch (Exception ex)
            {
                Logger.Error(
                    "AwsSnsTextMessageProvider::SendAsync",
                    ex,
                    context);

                throw;
            }
        }
    }
}
