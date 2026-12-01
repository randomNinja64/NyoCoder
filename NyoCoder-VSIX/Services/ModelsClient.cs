using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace NyoCoder
{
    /// <summary>
    /// Thrown when listing models from an OpenAI-compatible <c>/models</c> endpoint fails.
    /// </summary>
    public class ModelsException : Exception
    {
        public ModelsException(string message) : base(message) { }
        public ModelsException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Minimal client for OpenAI-compatible <c>/models</c>, over <see cref="JsonHttpClient"/>.
    /// </summary>
    public static class ModelsClient
    {
        /// <summary>
        /// Fetches model ids from <c>{baseUrl}/models</c>. Throws <see cref="ModelsException"/>
        /// if the server is unreachable or the response is invalid.
        /// </summary>
        public static IList<string> ListModels(string baseUrl, string apiKey)
        {
            if (TextNormalization.IsNullOrWhiteSpace(baseUrl))
                throw new ModelsException("LLM server URL is empty.");

            string url = baseUrl.Trim().TrimEnd('/') + "/models";
            string error;
            string body = JsonHttpClient.Send(url, apiKey, null, 30000, out error);
            if (body == null)
                throw new ModelsException("Unable to reach /models: " + error);
            return ParseModelIds(body);
        }

        private static IList<string> ParseModelIds(string body)
        {
            if (TextNormalization.IsNullOrWhiteSpace(body))
                throw new ModelsException("Models response was empty.");

            JObject root;
            try
            {
                root = JObject.Parse(body);
            }
            catch (Exception ex)
            {
                throw new ModelsException("Models response was not valid JSON.", ex);
            }

            JArray data = root["data"] as JArray;
            if (data == null)
                throw new ModelsException("Models response missing 'data' array.");

            List<string> ids = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken item in data)
            {
                JObject obj = item as JObject;
                if (obj == null)
                    continue;
                JToken idToken = obj["id"];
                if (idToken == null || idToken.Type != JTokenType.String)
                    continue;
                string id = ((string)idToken).Trim();
                if (id.Length == 0 || seen.Contains(id))
                    continue;
                seen.Add(id);
                ids.Add(id);
            }

            if (ids.Count == 0)
                throw new ModelsException("Models response contained no model ids.");

            ids.Sort(StringComparer.OrdinalIgnoreCase);
            return ids;
        }
    }
}
