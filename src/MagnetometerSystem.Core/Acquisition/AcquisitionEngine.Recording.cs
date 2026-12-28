using System.Diagnostics;
using MagnetometerSystem.Core.Protocol;

namespace MagnetometerSystem.Core.Acquisition;

public sealed partial class AcquisitionEngine
{
    private sealed partial class Receiver
    {
        private readonly long _epoch = Stopwatch.GetTimestamp();
        private Task _writer = Task.CompletedTask;
        private bool _prepared, _closed;
        private long _ordinal;
        public string? RawSessionId { get; private set; }
        public IRawRecording? Recording { get; } = recorder is IRawRecording { Enabled: true } file ? file : null;

        public async Task PrepareAsync(RawSession session)
        {
            try
            {
                RawSessionId = session.Id;
                await recorder!.PrepareAsync(session).ConfigureAwait(false);
                _prepared = true;
            }
            catch (Exception error)
            {
                ReceiveFault = AtProgress(AcquisitionFaultSource.Recording, error.Message, Recording?.Progress.Directory);
                throw;
            }
        }

        // 仅写入任务消费接收队列。解析可以落后任意距离，追读位置保存在磁盘。
        private async Task WriteRecordingAsync()
        {
            var file = Recording!;
            await using var cursor = _queue.ReadBatchesAsync().GetAsyncEnumerator();
            Task<bool>? next = null;
            try
            {
                var tick = Task.Delay(1000);
                while (true)
                {
                    next = cursor.MoveNextAsync().AsTask();
                    while (tick.IsCompleted || (!next.IsCompleted && await Task.WhenAny(next, tick).ConfigureAwait(false) == tick))
                    {
                        await file.CheckpointAsync().ConfigureAwait(false);
                        tick = Task.Delay(1000);
                    }
                    if (!await next.ConfigureAwait(false)) break;
                    await file.AppendBatchAsync(cursor.Current).ConfigureAwait(false);
                }
                await file.CheckpointAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                FileFailed(error);
                // 空闲时的刷盘也可能失败。先收回唯一的挂起读取，再释放迭代器。
                if (next != null && !next.IsCompleted) await next.ConfigureAwait(false);
                while (await cursor.MoveNextAsync().ConfigureAwait(false)) { }
            }
            finally { file.EndWriting(); }
        }

        private void IndexReading(ReceivedBlock block, bool accepted)
        {
            if (Recording == null || _parser is not IParserDiagnostics { Records: { } records }) return;
            int length = records.AcceptedLength;
            Recording.IndexFrame(new(accepted ? RawFrameKind.Accepted : RawFrameKind.NotAccepted,
                block.Segment, _parser.ConsumedBytes - length, length, accepted ? ++_ordinal : 0, ""));
        }

        private void FileFailed(Exception error)
        {
            if (ReceiveFault?.Source == AcquisitionFaultSource.Recording) return;
            var progress = Recording!.Progress;
            // 追加失败从首个未写块算，刷盘失败从最后一个成功检查点算。
            bool flush = error is RawRecordingException { DuringFlush: true };
            long sequence = flush ? progress.FlushedSequence : progress.LastSequence;
            long offset = flush ? progress.Flushed : progress.Written;
            long? frameOffset = (error as RawRecordingException)?.FrameIndexOffset;
            long failedBlock = frameOffset == null ? sequence + 1 : sequence;
            FailReceive(AcquisitionFaultSource.Recording, error.Message,
                new(failedBlock, Math.Max(1, progress.Segment), default, []), offset, progress.Directory, frameOffset);
        }

        public async Task CloseRecordingAsync()
        {
            if (_closed || Recording == null) return;
            _closed = true;
            owner._bus.Clock.Jumped -= Recording.ClockChanged;
            if (!_prepared) return;
            var status = owner.SaveState;
            var fault = ReceiveFault ?? DatabaseFault ?? ConnectionFault;
            try
            {
                await Recording.CloseAsync(new(Bytes, status.Accepted, status.Saved, _lastAcceptedEnd,
                    fault?.Reason ?? "正常停止", fault)).ConfigureAwait(false);
            }
            catch (Exception ex) { FileFailed(ex); UpdateUnaccepted(); }
        }
    }
}
