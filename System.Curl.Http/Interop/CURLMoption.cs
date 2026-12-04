namespace System.Curl.Http.Interop
{
    /// <summary>
    /// Опции multi-хэндла (<c>CURLMOPT_*</c>).
    /// Полное соответствие <c>multi.h</c> версии 8.18.
    /// </summary>
    internal static class CURLMoption
    {
        /// <summary><c>CURLMOPT_PIPELINING</c> — включить мультиплексирование.</summary>
        public const int PIPELINING = 3;
    }

    /// <summary>
    /// Битовая маска для <see cref="CURLMoption.PIPELINING"/>.
    /// </summary>
    internal static class CURLPIPE
    {
        /// <summary><c>CURLPIPE_NOTHING</c> — не мультиплексировать.</summary>
        public const long NOTHING = 0L;

        /// <summary><c>CURLPIPE_MULTIPLEX</c> — мультиплексировать (HTTP/2+).</summary>
        public const long MULTIPLEX = 2L;
    }
}