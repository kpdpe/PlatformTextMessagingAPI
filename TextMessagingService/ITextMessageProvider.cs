using Amazon.Lambda.Core;
using ScanPay.Communication.Model;
using ScanPay.DataModel.Model;
using System.Threading.Tasks;

namespace ScanPay.TextMessagingService
{
    public interface ITextMessageProvider :
        ICommunicationChannelProvider<
            TextMessageDb,
            TextMessageProviderResult>
    {
    }
}
