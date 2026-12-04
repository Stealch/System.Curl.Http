#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Curl.Http.Internal;

namespace System.Curl.Http.Curl
{
    /// <summary>
    /// Поток для чтения тела HTTP-ответа по мере поступления данных из libcurl.
    /// Заполняется из нативного <c>WRITEFUNCTION</c> (поток multi-цикла),
    /// читается пользователем через <see cref="ReadAsync"/>.
    /// </summary>
    internal sealed class CurlResponseStream : Stream
    {
        private const string Category = "CurlResponseStream";

        private readonly ConcurrentQueue<byte[]> _chunks = new ConcurrentQueue<byte[]>();
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);

        private byte[]? _currentChunk;
        private int _currentOffset;
        private bool _completed;
        private Exception? _exception;
        private bool _disposed;

        /// <summary>
        /// Возникает при освобождении потока. Используется для остановки
        /// producer'а (multi-цикла).
        /// </summary>
        public event Action? Disposed;

        /// <summary>
        /// Добавляет чанк данных. Вызывается из нативного callback'а (producer).
        /// После <see cref="Dispose"/> — no-op (не бросает): producer может
        /// продолжить писать, пока multi-цикл не остановится.
        /// </summary>
        /// <param name="buffer">Буфер с данными.</param>
        /// <param name="count">Количество байт.</param>
        public void Write(byte[] buffer, int count)
        {
            if (count <= 0 || _disposed)
            {
                Logger.Trace(Category, $"[write] skip: count={count}, disposed={_disposed}");
                return;
            }

            var chunk = new byte[count];
            Buffer.BlockCopy(buffer, 0, chunk, 0, count);
            _chunks.Enqueue(chunk);
            _signal.Release();
            Logger.Trace(Category, $"[write] enqueued: count={count}, queued={_chunks.Count}");
        }

        /// <summary>
        /// Сигнализирует успешное завершение передачи. После <see cref="Dispose"/> — no-op.
        /// </summary>
        public void Complete()
        {
            if (_disposed)
            {
                return;
            }

            _completed = true;
            _signal.Release();
            Logger.Trace(Category, $"[complete] completed, queued={_chunks.Count}");
        }

        /// <summary>
        /// Сигнализирует завершение с ошибкой. После <see cref="Dispose"/> — no-op.
        /// </summary>
        /// <param name="exception">Исключение, которое будет брошено читателю.</param>
        public void SetException(Exception exception)
        {
            if (_disposed)
            {
                return;
            }

            _exception = exception;
            _completed = true;
            _signal.Release();
            Logger.Trace(Category, $"[setexception] {exception.GetType().Name}: {exception.Message}");
        }

        // ================================================================
        //  Stream
        // ================================================================

        /// <inheritdoc />
        public override bool CanRead => true;

        /// <inheritdoc />
        public override bool CanSeek => false;

        /// <inheritdoc />
        public override bool CanWrite => false;

        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();

        /// <inheritdoc />
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count)
        {
            return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        }

        /// <inheritdoc />
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            if (offset < 0 || count < 0 || offset + count > buffer.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            if (count == 0)
            {
                return 0;
            }

            ThrowIfDisposed();

            Logger.Trace(Category, $"[read] start: count={count}, completed={_completed}, queued={_chunks.Count}, current={(_currentChunk == null ? "null" : _currentChunk.Length.ToString())}");

            while (true)
            {
                if (_currentChunk != null)
                {
                    var available = _currentChunk.Length - _currentOffset;
                    var toCopy = Math.Min(available, count);
                    Buffer.BlockCopy(_currentChunk, _currentOffset, buffer, offset, toCopy);
                    _currentOffset += toCopy;

                    if (_currentOffset >= _currentChunk.Length)
                    {
                        _currentChunk = null;
                        _currentOffset = 0;
                    }

                    Logger.Trace(Category, $"[read] from current: toCopy={toCopy}");
                    return toCopy;
                }

                if (_chunks.TryDequeue(out var chunk))
                {
                    _currentChunk = chunk;
                    _currentOffset = 0;
                    Logger.Trace(Category, $"[read] dequeued: len={chunk.Length}, remaining={_chunks.Count}");
                    continue;
                }

                if (_completed)
                {
                    if (_exception != null)
                    {
                        Logger.Trace(Category, $"[read] throw exception: {_exception.Message}");
                        throw _exception;
                    }

                    Logger.Trace(Category, "[read] EOF");
                    return 0;
                }

                Logger.Trace(Category, "[read] waiting on signal...");
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                Logger.Trace(Category, $"[read] signal received, queued={_chunks.Count}");
            }
        }

        /// <inheritdoc />
        public override void Flush()
        {
        }

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // ================================================================
        //  Освобождение
        // ================================================================

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(CurlResponseStream));
            }
        }

        /// <summary>
        /// Освобождает поток. Producer (<see cref="Write"/>) после этого — no-op.
        /// Сигналит подписчикам <see cref="Disposed"/> для остановки multi-цикла.
        /// </summary>
        /// <param name="disposing"><see langword="true"/> при явном вызове.</param>
        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Logger.Trace(Category, $"[dispose] queued={_chunks.Count}, completed={_completed}");

            if (disposing)
            {
                try
                {
                    Disposed?.Invoke();
                }
                catch
                {
                    // Подписчик не должен ломать dispose.
                }

                try
                {
                    _signal.Release();
                }
                catch (ObjectDisposedException)
                {
                    // уже освобождён
                }

                _signal.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}