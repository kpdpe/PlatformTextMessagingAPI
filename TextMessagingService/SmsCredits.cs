using System;
using System.Linq;

namespace ScanPay.TextMessagingService
{
    // One SMS credit per segment. GSM extension characters consume two septets;
    // non-GSM text uses UTF-16 code units (including surrogate pairs).
    public static class SmsCredits
    {
        private const string Basic = "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";
        private const string Extended = "\f^{}\\[~]|€";

        public static int Count(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                throw new ArgumentException("body is required.", nameof(body));
            int septets = 0;
            foreach (char c in body)
            {
                if (Basic.Contains(c)) septets++;
                else if (Extended.Contains(c)) septets += 2;
                else return body.Length <= 70 ? 1 : Pack(body.EnumerateRunes().Select(r => r.Utf16SequenceLength), 67);
            }
            return septets <= 160 ? 1 : Pack(body.Select(c => Extended.Contains(c) ? 2 : 1), 153);
        }

        private static int Pack(System.Collections.Generic.IEnumerable<int> widths, int capacity)
        {
            int parts = 1, used = 0;
            foreach (int width in widths)
            {
                // Do not split an escape sequence or a surrogate pair across parts.
                if (used + width > capacity) { parts++; used = 0; }
                used += width;
            }
            return parts;
        }

        public static bool HasAllowance(long remaining, long requested) =>
            requested > 0 && remaining >= requested;

        public static void RequireAllowance(long remaining, long requested)
        {
            if (!HasAllowance(remaining, requested))
                throw ScanPay.Utility.Model.ResponseStatusException.ResponseStatusFactory.TooManyRequests(
                    "You do not have enough SMS credits to send these text messages. " +
                    $"This send requires {requested} SMS credits, but only {remaining} are available. " +
                    "Add SMS credits, reduce the number of recipients, or shorten your message and try again.");
        }
    }
}
