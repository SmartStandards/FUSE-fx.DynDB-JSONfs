using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Encodes immutable, integrity-protected JSON documents.</summary>
  internal static class VersionCodec {
    /// <summary>Hashes a stable UTF-8 string for path identifiers and integrity.</summary>
    internal static string Hash(string value) {
      using (SHA256 algorithm = SHA256.Create()) {
        return BitConverter.ToString(algorithm.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
      }
    }

    /// <summary>Canonicalizes object member order while preserving array order and JSON values.</summary>
    internal static JToken Canonical(JToken token) {
      JObject obj = token as JObject;
      if (obj != null) {
        JObject result = new JObject();
        foreach (JProperty property in obj.Properties().OrderBy((p) => p.Name, StringComparer.Ordinal)) {
          result.Add(property.Name, Canonical(property.Value));
        }
        return result;
      }
      JArray array = token as JArray;
      if (array != null) {
        return new JArray(array.Select((item) => Canonical(item)));
      }
      if (token.Type == JTokenType.Date || token.Type == JTokenType.Bytes || token.Type == JTokenType.Guid || token.Type == JTokenType.Uri || token.Type == JTokenType.TimeSpan) {
        using (JsonTextReader reader = new JsonTextReader(new StringReader(token.ToString(Formatting.None)))) {
          reader.DateParseHandling = DateParseHandling.None;
          return JToken.ReadFrom(reader);
        }
      }
      return token.DeepClone();
    }

    /// <summary>Serializes a payload and embeds its checksum.</summary>
    internal static byte[] Encode(JObject payload) {
      JObject envelope = new JObject();
      envelope.Add("payload", Canonical(payload));
      envelope.Add("sha256", Hash(envelope["payload"].ToString(Formatting.None)));
      return Encoding.UTF8.GetBytes(envelope.ToString(Formatting.Indented));
    }

    /// <summary>Rejects incomplete or damaged envelopes.</summary>
    internal static JObject Decode(byte[] bytes) {
      using (JsonTextReader reader = new JsonTextReader(new StringReader(new UTF8Encoding(false, true).GetString(bytes)))) {
        reader.DateParseHandling = DateParseHandling.None;
        reader.MaxDepth = 128;
        JObject envelope = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) {
          throw new InvalidDataException("Unexpected trailing JSON content.");
        }
        JObject payload = envelope["payload"] as JObject;
        if (payload == null || (string)envelope["sha256"] != Hash(Canonical(payload).ToString(Formatting.None))) {
          throw new InvalidDataException("Invalid version checksum.");
        }
        return payload;
      }
    }
  }
}
