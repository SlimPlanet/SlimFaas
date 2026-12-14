using SlimData;

namespace SlimFaas.Database;



public class SlimFaasQueue(IDatabaseService databaseService) : ISlimFaasQueue
{
    private const string KeyPrefix = "Queue:";

    public async Task<string> EnqueueAsync(string key, byte[] message, RetryInformation retryInformation, string? newElementId = null) =>
        await databaseService.ListLeftPushAsync($"{KeyPrefix}{key}", message, retryInformation, newElementId);

    public async Task<IList<QueueData>?> DequeueAsync(string key, int count = 1, IList<string>? reservedIps = null)
    {
        string transaction = Guid.NewGuid().ToString();
        var data = await databaseService.ListRightPopAsync($"{KeyPrefix}{key}", transaction, count, reservedIps);
        if (data is not null)
            foreach (var item in data)
                item.ProducerToken = StreamPublication.Token(key, item.Id, item.TryNumber, transaction);
        return data;
    }

    public async Task ListCallbackAsync(string key, ListQueueItemStatus queueItemStatus) => await databaseService.ListCallbackAsync($"{KeyPrefix}{key}", queueItemStatus);

    public async Task<long> CountElementAsync(string key, IList<CountType> countTypes, int maximum = int.MaxValue) => await databaseService.ListCountAsync($"{KeyPrefix}{key}", countTypes, maximum);

    public async Task<IList<QueueData>> ListElementsAsync(string key, IList<CountType> countTypes, int maximum = int.MaxValue) =>
        await databaseService.ListCountElementAsync($"{KeyPrefix}{key}", countTypes, maximum);

    public Task<QueueDispatchState> GetDispatchStateAsync(string key) =>
        databaseService.GetQueueDispatchStateAsync($"{KeyPrefix}{key}");

}
