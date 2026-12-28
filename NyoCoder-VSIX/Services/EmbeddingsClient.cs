using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace NyoCoder
{
    /// <summary>
    /// Thrown when an embeddings request fails. Callers (the indexer / search tool)
    /// catch this to fall back gracefully.
    /// </summary>
    public class EmbeddingsException : Exception
    {
        public EmbeddingsException(string message) : base(message) { }
    }

    /// <summary>
    /// Minimal client for an OpenAI-compatible <c>/embeddings</c> endpoint, over
    /// <see cref="JsonHttpClient"/> (TLS enablement and curl HTTPS fallback).
    /// </summary>
    public class EmbeddingsClient
    {
        /// <summary>Number of inputs sent per request when embedding many chunks.</summary>
        public const int BatchSize = 32;

        private readonly string _apiKey;
        private readonly string _model;
        private readonly int _maxChars;

        public EmbeddingsClient(string endpoint, string apiKey, string model)
            : this(endpoint, apiKey, model, ConfigHandler.GetEmbeddingsMaxChars())
        {
        }

        public EmbeddingsClient(string endpoint, string apiKey, string model, int maxChars)
        {
            Endpoint = (endpoint ?? string.Empty).Trim();
            _apiKey = apiKey ?? string.Empty;
            _model = (model ?? string.Empty).Trim();
            _maxChars = maxChars > 0 ? maxChars : 2048;
        }

        /// <summary>
        /// Builds a client from config, or returns null if the embeddings endpoint/model
        /// are not configured (semantic search cannot run without them).
        /// </summary>
        public static EmbeddingsClient CreateFromConfig()
        {
            var provider = ConfigHandler.GetEmbeddingsProvider();
            string model = ConfigHandler.GetEmbeddingsModel();
            if (provider == null || TextNormalization.IsNullOrWhiteSpace(provider.ServerUrl) || TextNormalization.IsNullOrWhiteSpace(model))
                return null;
            return new EmbeddingsClient(
                provider.ServerUrl,
                provider.ApiKey,
                model,
                ConfigHandler.GetEmbeddingsMaxChars());
        }

        internal string Endpoint { get; private set; }

        /// <summary>Embeds a single text, returning its vector (or null on failure).</summary>
        public float[] Embed(string text)
        {
            List<float[]> result = EmbedBatch(new List<string> { text ?? string.Empty });
            return (result != null && result.Count > 0) ? result[0] : null;
        }

        /// <summary>
        /// Embeds a list of texts, preserving input order. Sends requests in batches of
        /// <see cref="BatchSize"/>. Throws <see cref="EmbeddingsException"/> on failure.
        /// Oversized inputs are truncated to the configured max character length.
        /// </summary>
        public List<float[]> EmbedBatch(IList<string> texts)
        {
            return EmbedBatch(texts, null);
        }

        /// <summary>
        /// As <see cref="EmbedBatch(IList{string})"/>, calling <paramref name="onProgress"/>
        /// (texts embedded so far, total) after each request.
        /// </summary>
        public List<float[]> EmbedBatch(IList<string> texts, Action<int, int> onProgress)
        {
            List<float[]> results = new List<float[]>();
            if (texts == null || texts.Count == 0)
                return results;

            for (int start = 0; start < texts.Count; start += BatchSize)
            {
                int count = Math.Min(BatchSize, texts.Count - start);

                JArray input = new JArray();
                for (int i = 0; i < count; i++)
                    input.Add(TruncateForEmbed(texts[start + i]));

                JObject payload = new JObject();
                payload["model"] = _model;
                payload["input"] = input;

                string error;
                string json = JsonHttpClient.Send(
                    Endpoint.TrimEnd('/') + "/embeddings", _apiKey, payload.ToString(Formatting.None), 120000, out error);
                if (json == null)
                    throw new EmbeddingsException("Embeddings request failed: " + error);

                float[][] batch = ParseBatch(json, count);
                for (int i = 0; i < count; i++)
                    results.Add(batch[i]);

                if (onProgress != null)
                    onProgress(results.Count, texts.Count);
            }

            return results;
        }

        private string TruncateForEmbed(string text)
        {
            if (text == null)
                return string.Empty;
            if (text.Length <= _maxChars)
                return text;
            return text.Substring(0, _maxChars);
        }

        private static float[][] ParseBatch(string json, int expectedCount)
        {
            JObject root;
            try { root = JObject.Parse(json); }
            catch (Exception ex) { throw new EmbeddingsException("Invalid embeddings response: " + ex.Message); }

            JToken errToken = root["error"];
            if (errToken != null && errToken.Type != JTokenType.Null)
                throw new EmbeddingsException("Embeddings API error: " + errToken.ToString());

            JArray data = root["data"] as JArray;
            if (data == null)
                throw new EmbeddingsException("Embeddings response missing 'data' array.");

            float[][] batch = new float[expectedCount][];
            int sequential = 0;

            foreach (JToken token in data)
            {
                JObject item = token as JObject;
                if (item == null)
                    continue;

                JArray embedding = item["embedding"] as JArray;
                if (embedding == null)
                    continue;

                float[] vector = new float[embedding.Count];
                for (int i = 0; i < embedding.Count; i++)
                    vector[i] = (float)embedding[i];

                int index;
                JToken indexToken = item["index"];
                if (indexToken != null && indexToken.Type == JTokenType.Integer)
                    index = (int)indexToken;
                else
                    index = sequential;

                if (index >= 0 && index < expectedCount)
                    batch[index] = vector;

                sequential++;
            }

            for (int i = 0; i < expectedCount; i++)
            {
                if (batch[i] == null)
                    throw new EmbeddingsException("Embeddings response returned fewer vectors than requested.");
            }

            return batch;
        }
    }
}
