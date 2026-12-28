using MagnetometerSystem.Core.Acquisition;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace MagnetometerSystem.Core.Tests;

public class ReceiveQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly DateTime Start = new(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
    private const int OneByteCost = ReceiveQueue.BlockOverhead + 1;

    private static ReceivedBlock Block(int sequence, int size = 1)
    {
        var data = new byte[size];
        data[0] = (byte)(sequence % 256);
        return new ReceivedBlock(sequence, 1, Start.AddTicks(sequence), data);
    }

    [Fact]
    public async Task FirstQueuedBlockHasNoBatchingDelayAndLaterBatchesRespectBytesAndSegments()
    {
        var queue = new ReceiveQueue(1024 * 1024, TimeSpan.Zero);
        Assert.True(queue.Enqueue(Block(1)));
        await using var reader = queue.ReadBatchesAsync().GetAsyncEnumerator();
        var first = reader.MoveNextAsync();
        Assert.True(first.IsCompletedSuccessfully);
        Assert.True(await first);
        Assert.Equal(1, Assert.Single(reader.Current).Sequence);

        Assert.True(queue.Enqueue(Block(2, 128 * 1024)));
        Assert.True(queue.Enqueue(Block(3, 128 * 1024)));
        Assert.True(queue.Enqueue(Block(4)));
        queue.EndSegment(1);
        Assert.True(queue.Enqueue(new(5, 2, Start.AddTicks(5), [5])));
        queue.Complete();
        var batches = new List<long[]>();
        while (await reader.MoveNextAsync()) batches.Add(reader.Current.Select(b => b.Sequence).ToArray());
        Assert.Equal(new long[][] { [2, 3], [4], [0], [5] }, batches.ToArray());
    }

    [Fact]
    public async Task BudgetIncludesBlockOverheadAndNeverEvictsOlderData()
    {
        var queue = new ReceiveQueue(2 * ReceiveQueue.BlockOverhead + 8, TimeSpan.Zero);
        Assert.True(queue.Enqueue(Block(1, 3)));
        Assert.False(queue.Enqueue(Block(2, 6))); // 差一个字节，不能挤掉前一块
        Assert.True(queue.Enqueue(Block(3, 5)));
        Assert.False(queue.Enqueue(Block(4)));
        queue.Complete();
        await AssertOrderAsync(queue, 1, 3);
    }

    [Fact]
    public async Task TimedOutBlockDoesNotReappearDuringStop()
    {
        var wait = TimeSpan.FromMilliseconds(50);
        var queue = new ReceiveQueue(OneByteCost, wait);
        Assert.True(queue.Enqueue(Block(1)));
        try
        {
            await Task.Run(() =>
            {
                var started = Stopwatch.GetTimestamp();
                Assert.False(queue.Enqueue(Block(2)));
                Assert.True(Stopwatch.GetElapsedTime(started) >= wait);
            }).WaitAsync(Timeout);
        }
        finally { queue.RequestStop(); }
        queue.Complete();
        await AssertOrderAsync(queue, 1);
    }

    [Fact]
    public async Task TakingOneBlockReleasesItsCapacityBeforeTheConsumerResumes()
    {
        var queue = new ReceiveQueue(2 * OneByteCost, TimeSpan.FromMinutes(1));
        Assert.True(queue.Enqueue(Block(1)));
        Assert.True(queue.Enqueue(Block(2)));
        await using var reader = queue.ReadAllAsync().GetAsyncEnumerator();
        try
        {
            var pending = StartBlockedWriter(queue, Block(3));
            await AssertNextAsync(reader, 1);
            // 消费者仍在处理第一块，未请求第二块。第三块此时已经可以入队。
            Assert.True(await pending.WaitAsync(Timeout));
            queue.Complete();
            await AssertNextAsync(reader, 2);
            await AssertNextAsync(reader, 3);
            Assert.False(await reader.MoveNextAsync());
        }
        finally { queue.RequestStop(); }
    }

    [Fact]
    public async Task StopWakesBlockedCallbackAndHandsOffExactlyOneTailAfterQueuedBlocks()
    {
        var queue = new ReceiveQueue(2 * OneByteCost, TimeSpan.FromMinutes(1));
        Assert.True(queue.Enqueue(Block(1)));
        Assert.True(queue.Enqueue(Block(2)));
        var last = new ReceivedBlock(3, 2, Start.AddSeconds(1), new byte[] { 0, 0xFF });
        Task<bool> pending;
        try { pending = StartBlockedWriter(queue, last); }
        finally { queue.RequestStop(); }
        // 停止者先等物理回调返回，再排空队列。消费者尚未启动，唤醒不依赖释放容量。
        Assert.True(await pending.WaitAsync(Timeout));
        queue.RequestStop();
        await using var reader = queue.ReadAllAsync().GetAsyncEnumerator();
        await AssertNextAsync(reader, 1);
        Assert.False(queue.Enqueue(Block(4))); // 已有空位，也不能越过移交的尾块
        queue.Complete();
        await AssertNextAsync(reader, 2);
        await AssertNextAsync(reader, 3);
        Assert.Equal(last, reader.Current);
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task StopBeforeLastCallbackStillHonorsTheMaximumBlockSize()
    {
        var queue = new ReceiveQueue(OneByteCost, TimeSpan.Zero);
        Assert.False(queue.Enqueue(Block(1, 2)));
        Assert.True(queue.Enqueue(Block(2)));
        queue.RequestStop();
        Assert.False(queue.Enqueue(Block(3, 2)));
        Assert.True(queue.Enqueue(Block(4)));
        queue.Complete();
        await AssertOrderAsync(queue, 2, 4);
    }

    [Fact]
    public async Task MoreThan8192SingleByteBlocksFitInTheByteBudgetAndDrainInOrder()
    {
        const int count = 16_384;
        var queue = new ReceiveQueue(count * OneByteCost, TimeSpan.Zero);
        for (int i = 1; i <= count; i++) Assert.True(queue.Enqueue(Block(i)));
        Assert.False(queue.Enqueue(Block(count + 1)));
        queue.Complete();
        int read = 0;
        await foreach (var block in queue.ReadAllAsync())
        {
            read++;
            Assert.Equal(read, block.Sequence);
            Assert.Equal((byte)(read % 256), block.Data.Span[0]);
        }
        Assert.Equal(count, read);
    }

    private static async Task AssertNextAsync(IAsyncEnumerator<ReceivedBlock> reader, long sequence)
    {
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal(sequence, reader.Current.Sequence);
    }

    private static async Task AssertOrderAsync(ReceiveQueue queue, params long[] expected)
    {
        var actual = new List<long>();
        await foreach (var block in queue.ReadAllAsync()) actual.Add(block.Sequence);
        Assert.Equal(expected, actual);
    }

    private static Task<bool> StartBlockedWriter(ReceiveQueue queue, ReceivedBlock block)
    {
        // 独立线程只调用一次 Enqueue。等它实际进入等待后才触发取数或停止，不靠延时猜测时序。
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new Thread(() =>
        {
            try { result.SetResult(queue.Enqueue(block)); }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true };
        writer.Start();
        Assert.True(SpinWait.SpinUntil(() => result.Task.IsCompleted ||
            (writer.ThreadState & ThreadState.WaitSleepJoin) != 0, Timeout));
        Assert.False(result.Task.IsCompleted);
        return result.Task;
    }
}
