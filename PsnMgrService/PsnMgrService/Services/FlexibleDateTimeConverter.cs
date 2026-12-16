using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PsnMgrService.Services
{
    /// <summary>
    /// 时间字段容错解析：System.Text.Json 默认只接受 ISO 8601（"yyyy-MM-ddTHH:mm:ss"），
    /// 而历史调用方（列表 GET 与导出 POST 共用同一份 query）常传空格分隔的 "yyyy-MM-dd HH:mm:ss"，
    /// 直接导致 [FromBody] 反序列化抛 JsonException → 400（前端只看到“服务返回异常”）。
    /// 这里在读取时同时兼容空格/T 分隔及纯日期，写出仍用 ISO 8601，影响范围仅限标注该特性字段。
    /// </summary>
    public sealed class FlexibleDateTimeConverter : JsonConverter<DateTime?>
    {
        private static readonly string[] Formats =
        {
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
            "yyyy-MM-ddTHH:mm:sszzz",
            "yyyy-MM-dd HH:mm",
            "yyyy-MM-ddTHH:mm",
            "yyyy-MM-dd",
        };

        public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType == JsonTokenType.String)
            {
                var text = reader.GetString();
                if (string.IsNullOrWhiteSpace(text)) return null;
                if (DateTime.TryParseExact(text.Trim(), Formats, CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces, out var exact)) return exact;
                if (DateTime.TryParse(text.Trim(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces, out var loose)) return loose;
            }
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetDateTime(out var fromNumber))
                return fromNumber;
            return null;
        }

        public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
        {
            if (!value.HasValue) writer.WriteNullValue();
            else writer.WriteStringValue(value.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        }
    }
}
