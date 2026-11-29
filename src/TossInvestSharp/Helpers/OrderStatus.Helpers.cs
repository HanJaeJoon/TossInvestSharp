namespace TossInvestSharp.Models
{
    public readonly partial struct OrderStatus
    {
        /// <summary>
        /// True for the statuses that are always final: filled, canceled, rejected, replaced, cancel rejected and replace
        /// rejected. <see cref="PartialFilled"/> counts as open although such an order can also be finished; whether it is
        /// finished shows only in the closed list (<see cref="OrdersApi.GetClosedOrdersAsync"/> or
        /// <see cref="OrdersApi.FindClosedOrderAsync"/>).
        /// </summary>
        public bool IsClosed =>
            this == Filled || this == Canceled || this == Rejected || this == Replaced || this == CancelRejected || this == ReplaceRejected;

        /// <summary>
        /// True for every status that is not always final, <see cref="PartialFilled"/> included (see <see cref="IsClosed"/>).
        /// A <c>default</c> or unknown status is open so that it keeps being tracked.
        /// </summary>
        public bool IsOpen => !IsClosed;
    }
}
