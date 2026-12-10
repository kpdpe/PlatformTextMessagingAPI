using Amazon.Lambda.Core;
using ScanPay.Utility.Model;
using System;

namespace ScanPay.TextMessagingService
{
    public static class TextMessageProviderFactory
    {
        public static ITextMessageProvider Create(
            ILambdaContext context)
        {
            string provider =
                Environment.GetEnvironmentVariable(
                    "TEXT_MESSAGE_PROVIDER")
                ?? Environment.GetEnvironmentVariable(
                    "TEXT_MESSAGING_PROVIDER")
                ?? "AWS_SNS";

            if (FormatValue.EmptyValue(provider) ||
                string.Equals(
                    provider,
                    "NONE",
                    StringComparison.OrdinalIgnoreCase))
            {
                return new NotConfiguredTextMessageProvider();
            }

            if (string.Equals(
                    provider,
                    "AWS_SNS",
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(
                    provider,
                    "SNS",
                    StringComparison.OrdinalIgnoreCase))
            {
                return new AwsSnsTextMessageProvider(context);
            }

            Logger.LogLine(
                $"Text message provider '{provider}' is not implemented.",
                context);

            return new NotConfiguredTextMessageProvider();
        }
    }
}
