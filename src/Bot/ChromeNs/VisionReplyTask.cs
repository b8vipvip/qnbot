using Bot.ChatRecord;
using System;

namespace Bot.ChromeNs
{
    internal sealed class VisionReplyTask
    {
        private string _shopId = string.Empty;

        public string ShopId
        {
            get { return _shopId; }
            set { _shopId = value ?? string.Empty; }
        }

        // Historical in-process compatibility alias. This value is ShopId, never ShopAccessKey.
        public string ShopKey
        {
            get { return ShopId; }
            set { ShopId = value; }
        }
        public string SellerNick { get; set; }
        public string BuyerNick { get; set; }
        public string MessageKey { get; set; }
        public QNChatMessage Message { get; set; }
        public CDPClient BrowserClient { get; set; }
        public string CombinedQuestion { get; set; }
        public bool DeferLearningUntilDelivered { get; set; }
        public DateTime CreatedAt { get; set; }
        public string EndpointId { get; set; }

        public VisionReplyTask()
        {
            CreatedAt = DateTime.Now;
        }
    }
}
