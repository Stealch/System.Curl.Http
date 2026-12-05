#nullable enable

using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using System.Curl.Http.Curl;
using System.Curl.Http.Internal;

namespace System.Curl.Http
{
    /// <summary>
    /// Тело HTTP-ответа, читаемое потоком по мере поступления данных из libcurl.
    /// Используется при <see cref="HttpCompletionOption.ResponseHeadersRead"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Оборачивает <see cref="CurlResponseStream"/> и владеет им: при
    /// <see cref="Dispose(bool)"/> поток освобождается.
    /// </para>
    /// <para>
    /// Длина тела заранее неизвестна (<see cref="TryComputeLength"/> возвращает
    /// <see langword="false"/>), поэтому <c>Content-Length</c> не вычисляется.
    /// </para>
    /// </remarks>
    internal sealed class StreamingHttpContent : HttpContent
    {
        private const string Category = "StreamingHttpContent";

        private readonly CurlResponseStream _stream;

        /// <summary>
        /// Создаёт тело поверх указанного потока.
        /// </summary>
        /// <param name="stream">Поток с данными ответа.</param>
        public StreamingHttpContent(CurlResponseStream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        /// <inheritdoc />
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

            // BCL-путь (ReadAsStreamAsync/ReadAsByteArrayAsync/ReadAsStringAsync)
            // буферизует тело через этот метод. Копируем данные из
            // CurlResponseStream в целевой поток — это не настоящий стриминг
            // (BCL в net48 не поддерживает его через HttpContent), но
            // обеспечивает совместимость API.
            Logger.Trace(Category, "[serialize] copying CurlResponseStream to target");

            var buffer = new byte[81920];
            int read;
            while ((read = await _stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                await stream.WriteAsync(buffer, 0, read).ConfigureAwait(false);
            }

            Logger.Trace(Category, "[serialize] done");
        }

        /// <inheritdoc />
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        /// <inheritdoc />
        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            // Отдаём поток как есть — без буферизации.
            Logger.Trace(Category, "[create-read-stream] called, returning CurlResponseStream");
            return Task.FromResult<Stream>(_stream);
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            Logger.Trace(Category, $"[dispose] disposing={disposing}, canRead={_stream.CanRead}");
            if (disposing)
            {
                _stream.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}