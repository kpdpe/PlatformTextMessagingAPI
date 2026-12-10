using ScanPay.Communication.Model;
using ScanPay.Utility.Model;

namespace ScanPay.TextMessagingService
{
    public class TextMessageProviderResult :
        CommunicationProviderResult
    {
        public int SegmentCount { get; set; }

        public decimal Cost { get; set; }

        public TextMessageProviderResult()
        {
            ChannelType =
                CommunicationChannelType.TextMessage;
        }
    }
}
