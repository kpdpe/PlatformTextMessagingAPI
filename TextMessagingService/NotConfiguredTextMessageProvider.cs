using Amazon.Lambda.Core;
using ScanPay.Communication.Model;
using ScanPay.DataModel.Model;
using ScanPay.TextMessaging.Model;
using ScanPay.Utility.Model;
using System.Threading.Tasks;
using static ScanPay.Utility.Model.ResponseStatusException;

namespace ScanPay.TextMessagingService
{
    public class NotConfiguredTextMessageProvider :
        ITextMessageProvider
    {
        public string ChannelType =>
            CommunicationChannelType.TextMessage;

        public bool IsConfigured =>
            false;

        public Task<TextMessageProviderResult> SendAsync(
            TextMessageDb message,
            ILambdaContext context)
        {
            throw ResponseStatusFactory.BadRequest(
                "Text messaging provider is not configured.");
        }
    }
}
