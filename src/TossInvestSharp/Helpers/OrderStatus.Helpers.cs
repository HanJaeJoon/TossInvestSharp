namespace TossInvestSharp.Models
{
    public readonly partial struct OrderStatus
    {
        /// <summary>
        /// True for the statuses the API lists under its CLOSED filter: filled, canceled, rejected, replaced, cancel rejected
        /// and replace rejected.
        /// </summary>
        public bool IsClosed =>
            this == Filled || this == Canceled || this == Rejected || this == Replaced || this == CancelRejected || this == ReplaceRejected;

        /// <summary>True for every status that is not closed, unknown values included, so an unknown status keeps being tracked.</summary>
        public bool IsOpen => !IsClosed;
    }
}
