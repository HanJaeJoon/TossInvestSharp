namespace TossInvestSharp.Internal
{
    internal static class Tasks
    {
        /// <summary>Runs <paramref name="task"/> to completion for others while letting one caller stop waiting.</summary>
        internal static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled || task.IsCompleted)
                return await task.ConfigureAwait(false);
            var cancelled = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelled.TrySetCanceled(cancellationToken)))
            {
                var winner = await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
                return await winner.ConfigureAwait(false);
            }
        }
    }
}
