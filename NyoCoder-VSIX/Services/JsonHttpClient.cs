using System;
using System.IO;
using System.Net;
using System.Text;

namespace NyoCoder
{
    /// <summary>
    /// Buffered JSON HTTP (models, embeddings, Jev) with the same curl.exe fallback as chat.
    /// Streaming chat completions stay on their own path.
    /// </summary>
    internal static class JsonHttpClient
    {
        static JsonHttpClient()
        {
            TlsConfig.EnsureModernProtocols();
        }

        /// <summary>
        /// POSTs <paramref name="jsonBody"/>, or GETs when it is null. Returns the response body,
        /// or null with <paramref name="error"/> set; a curl failure's error starts "curl: ".
        /// </summary>
        public static string Send(string url, string apiKey, string jsonBody, int timeoutMs, out string error)
        {
            error = null;
            string key = apiKey ?? string.Empty;
            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = jsonBody == null ? "GET" : "POST";
                request.Accept = "application/json";
                if (key.Length > 0)
                    request.Headers.Add("Authorization", "Bearer " + key);
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;

                if (jsonBody != null)
                {
                    request.ContentType = "application/json";
                    byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
                    request.ContentLength = bytes.Length;
                    using (Stream stream = request.GetRequestStream())
                        stream.Write(bytes, 0, bytes.Length);
                }

                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                using (Stream responseStream = response.GetResponseStream())
                using (StreamReader reader = new StreamReader(responseStream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
            catch (Exception ex)
            {
                if (TlsCurlFallback.CanAttempt(url, CurlClient.GetCurlPath(), ex))
                {
                    int exitCode;
                    string body = CurlClient.SendJson(url, key, jsonBody, timeoutMs, out exitCode);
                    if (exitCode == 0 && !string.IsNullOrEmpty(body))
                        return body;
                    error = "curl: " + (body ?? ex.Message);
                    return null;
                }

                error = ErrorText(ex);
                return null;
            }
        }

        /// <summary>
        /// A failed request, for a message: the exception's message, then " — {the server's body}"
        /// (cut at 500 characters) when the server answered with one.
        /// </summary>
        private static string ErrorText(Exception ex)
        {
            WebException webEx = ex as WebException;
            if (webEx == null || webEx.Response == null)
                return ex.Message;

            string body = null;
            try
            {
                using (StreamReader reader = new StreamReader(webEx.Response.GetResponseStream(), Encoding.UTF8))
                    body = reader.ReadToEnd().Trim();
            }
            catch
            {
            }

            if (string.IsNullOrEmpty(body))
                return ex.Message;
            return ex.Message + " — " + (body.Length > 500 ? body.Substring(0, 500) + "..." : body);
        }
    }
}
