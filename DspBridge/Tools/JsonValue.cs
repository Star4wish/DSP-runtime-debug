// Ported from IcarusII v1.0.0 (MIT License, from_dsp_bwiki-IcarusII). See IcarusII-MIT.txt.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DspBridge.Tools
{
	public enum JsonKind
	{
		Null,
		Bool,
		Number,
		String,
		Array,
		Object
	}
	public sealed class JsonValue
	{
		private sealed class ParserState
		{
			public int Index;
		}

		private const int MaxDepth = 64;

		private readonly JsonKind _kind;

		private readonly bool _bool;

		private readonly double _number;

		private readonly string _string;

		private List<KeyValuePair<string, JsonValue>> _members;

		private Dictionary<string, JsonValue> _memberIndex;

		private List<JsonValue> _items;

		private static readonly JsonValue NullValue = new JsonValue();

		public static JsonValue Null => NullValue;

		public JsonKind Kind => _kind;

		public bool IsNull => _kind == JsonKind.Null;

		public bool IsObject => _kind == JsonKind.Object;

		public bool IsArray => _kind == JsonKind.Array;

		public bool IsString => _kind == JsonKind.String;

		public JsonValue this[string key]
		{
			get
			{
				if (_kind != JsonKind.Object || key == null)
				{
					return NullValue;
				}
				if (!_memberIndex.TryGetValue(key, out var value))
				{
					return NullValue;
				}
				return value;
			}
		}

		public IEnumerable<KeyValuePair<string, JsonValue>> Members
		{
			get
			{
				if (_kind != JsonKind.Object)
				{
					yield break;
				}
				foreach (KeyValuePair<string, JsonValue> member in _members)
				{
					yield return member;
				}
			}
		}

		public JsonValue this[int index]
		{
			get
			{
				if (_kind != JsonKind.Array || index < 0 || index >= _items.Count)
				{
					return NullValue;
				}
				return _items[index];
			}
		}

		public int Count
		{
			get
			{
				if (_kind != JsonKind.Array)
				{
					if (_kind != JsonKind.Object)
					{
						return 0;
					}
					return _members.Count;
				}
				return _items.Count;
			}
		}

		public IEnumerable<JsonValue> Items
		{
			get
			{
				if (_kind != JsonKind.Array)
				{
					yield break;
				}
				foreach (JsonValue item in _items)
				{
					yield return item;
				}
			}
		}

		private JsonValue()
		{
			_kind = JsonKind.Null;
		}

		private JsonValue(bool v)
		{
			_kind = JsonKind.Bool;
			_bool = v;
		}

		private JsonValue(double v)
		{
			_kind = JsonKind.Number;
			_number = v;
		}

		private JsonValue(string v)
		{
			_kind = JsonKind.String;
			_string = v ?? string.Empty;
		}

		private JsonValue(JsonKind kind)
		{
			_kind = kind;
			if (kind == JsonKind.Array)
			{
				_items = new List<JsonValue>();
			}
			if (kind == JsonKind.Object)
			{
				_members = new List<KeyValuePair<string, JsonValue>>();
				_memberIndex = new Dictionary<string, JsonValue>(StringComparer.Ordinal);
			}
		}

		public static JsonValue Of(bool v)
		{
			return new JsonValue(v);
		}

		public static JsonValue Of(double v)
		{
			return new JsonValue(v);
		}

		public static JsonValue Of(int v)
		{
			return new JsonValue(v);
		}

		public static JsonValue Of(long v)
		{
			return new JsonValue(v);
		}

		public static JsonValue Of(string v)
		{
			if (v != null)
			{
				return new JsonValue(v);
			}
			return NullValue;
		}

		public static JsonValue NewArray()
		{
			return new JsonValue(JsonKind.Array);
		}

		public static JsonValue NewObject()
		{
			return new JsonValue(JsonKind.Object);
		}

		public bool Has(string key)
		{
			if (_kind == JsonKind.Object && key != null)
			{
				return _memberIndex.ContainsKey(key);
			}
			return false;
		}

		public JsonValue Set(string key, JsonValue value)
		{
			RequireKind(JsonKind.Object);
			if (key == null)
			{
				throw new ArgumentNullException("key");
			}
			value = value ?? NullValue;
			if (_memberIndex.ContainsKey(key))
			{
				for (int i = 0; i < _members.Count; i++)
				{
					if (string.Equals(_members[i].Key, key, StringComparison.Ordinal))
					{
						_members[i] = new KeyValuePair<string, JsonValue>(key, value);
						break;
					}
				}
			}
			else
			{
				_members.Add(new KeyValuePair<string, JsonValue>(key, value));
			}
			_memberIndex[key] = value;
			return this;
		}

		public JsonValue Set(string key, string value)
		{
			return Set(key, Of(value));
		}

		public JsonValue Set(string key, bool value)
		{
			return Set(key, Of(value));
		}

		public JsonValue Set(string key, int value)
		{
			return Set(key, Of(value));
		}

		public JsonValue Set(string key, long value)
		{
			return Set(key, Of(value));
		}

		public JsonValue Set(string key, double value)
		{
			return Set(key, Of(value));
		}

		public JsonValue SetIfNotNull(string key, string value)
		{
			if (value != null)
			{
				Set(key, Of(value));
			}
			return this;
		}

		public JsonValue Add(JsonValue value)
		{
			RequireKind(JsonKind.Array);
			_items.Add(value ?? NullValue);
			return this;
		}

		public JsonValue Add(string value)
		{
			return Add(Of(value));
		}

		public JsonValue Add(double value)
		{
			return Add(Of(value));
		}

		public JsonValue Add(int value)
		{
			return Add(Of(value));
		}

		public JsonValue Add(long value)
		{
			return Add(Of(value));
		}

		public JsonValue Add(bool value)
		{
			return Add(Of(value));
		}

		public string AsString(string fallback = null)
		{
			if (_kind == JsonKind.String)
			{
				return _string;
			}
			return fallback;
		}

		public bool AsBool(bool fallback = false)
		{
			if (_kind == JsonKind.Bool)
			{
				return _bool;
			}
			if (_kind == JsonKind.Number)
			{
				return _number != 0.0;
			}
			return fallback;
		}

		public double AsDouble(double fallback = 0.0)
		{
			if (_kind == JsonKind.Number)
			{
				return _number;
			}
			if (_kind == JsonKind.String && double.TryParse(_string, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
			{
				return result;
			}
			return fallback;
		}

		public long AsLong(long fallback = 0L)
		{
			if (_kind != JsonKind.Number)
			{
				return fallback;
			}
			if (_number > 9.223372036854776E+18 || _number < -9.223372036854776E+18)
			{
				return fallback;
			}
			return (long)Math.Round(_number, MidpointRounding.AwayFromZero);
		}

		public int AsInt(int fallback = 0)
		{
			long num = AsLong(fallback);
			if (num > int.MaxValue || num < int.MinValue)
			{
				return fallback;
			}
			return (int)num;
		}

		private void RequireKind(JsonKind expected)
		{
			if (_kind != expected)
			{
				throw new InvalidOperationException($"JsonValue 类型为 {_kind}，但期望 {expected}");
			}
		}

		public override string ToString()
		{
			return ToJson();
		}

		public string ToJson()
		{
			StringBuilder stringBuilder = new StringBuilder(256);
			Write(stringBuilder);
			return stringBuilder.ToString();
		}

		private void Write(StringBuilder sb)
		{
			switch (_kind)
			{
			case JsonKind.Null:
				sb.Append("null");
				break;
			case JsonKind.Bool:
				sb.Append(_bool ? "true" : "false");
				break;
			case JsonKind.Number:
				WriteNumber(sb, _number);
				break;
			case JsonKind.String:
				WriteString(sb, _string);
				break;
			case JsonKind.Array:
			{
				sb.Append('[');
				for (int j = 0; j < _items.Count; j++)
				{
					if (j > 0)
					{
						sb.Append(',');
					}
					_items[j].Write(sb);
				}
				sb.Append(']');
				break;
			}
			case JsonKind.Object:
			{
				sb.Append('{');
				for (int i = 0; i < _members.Count; i++)
				{
					if (i > 0)
					{
						sb.Append(',');
					}
					WriteString(sb, _members[i].Key);
					sb.Append(':');
					_members[i].Value.Write(sb);
				}
				sb.Append('}');
				break;
			}
			}
		}

		private static void WriteNumber(StringBuilder sb, double v)
		{
			if (double.IsNaN(v) || double.IsInfinity(v))
			{
				sb.Append("null");
			}
			else if (v == Math.Floor(v) && v >= -9.223372036854776E+18 && v <= 9.223372036854776E+18)
			{
				sb.Append(((long)v).ToString(CultureInfo.InvariantCulture));
			}
			else
			{
				sb.Append(v.ToString("R", CultureInfo.InvariantCulture));
			}
		}

		private static void WriteString(StringBuilder sb, string s)
		{
			sb.Append('"');
			foreach (char c in s)
			{
				switch (c)
				{
				case '"':
					sb.Append("\\\"");
					continue;
				case '\\':
					sb.Append("\\\\");
					continue;
				case '\b':
					sb.Append("\\b");
					continue;
				case '\f':
					sb.Append("\\f");
					continue;
				case '\n':
					sb.Append("\\n");
					continue;
				case '\r':
					sb.Append("\\r");
					continue;
				case '\t':
					sb.Append("\\t");
					continue;
				}
				if (c < ' ')
				{
					StringBuilder stringBuilder = sb.Append("\\u");
					int num = c;
					stringBuilder.Append(num.ToString("x4", CultureInfo.InvariantCulture));
				}
				else
				{
					sb.Append(c);
				}
			}
			sb.Append('"');
		}

		public static JsonValue Parse(string json)
		{
			if (json == null)
			{
				throw new JsonParseException("输入为 null");
			}
			ParserState parserState = new ParserState();
			JsonValue result = ParseValue(json, parserState, 0);
			SkipWhitespace(json, parserState);
			if (parserState.Index != json.Length)
			{
				throw new JsonParseException($"第 {parserState.Index} 个字符后存在多余内容");
			}
			return result;
		}

		public static bool TryParse(string json, out JsonValue value)
		{
			try
			{
				value = Parse(json);
				return true;
			}
			catch (JsonParseException)
			{
				value = NullValue;
				return false;
			}
		}

		private static JsonValue ParseValue(string s, ParserState state, int depth)
		{
			if (depth > 64)
			{
				throw new JsonParseException("嵌套层级过深");
			}
			SkipWhitespace(s, state);
			if (state.Index >= s.Length)
			{
				throw new JsonParseException("内容意外结束");
			}
			switch (s[state.Index])
			{
			case '{':
				return ParseObject(s, state, depth);
			case '[':
				return ParseArray(s, state, depth);
			case '"':
				return Of(ParseString(s, state));
			case 't':
				Expect(s, state, "true");
				return Of(v: true);
			case 'f':
				Expect(s, state, "false");
				return Of(v: false);
			case 'n':
				Expect(s, state, "null");
				return NullValue;
			default:
				return Of(ParseNumber(s, state));
			}
		}

		private static JsonValue ParseObject(string s, ParserState state, int depth)
		{
			JsonValue jsonValue = NewObject();
			state.Index++;
			SkipWhitespace(s, state);
			if (state.Index < s.Length && s[state.Index] == '}')
			{
				state.Index++;
				return jsonValue;
			}
			while (true)
			{
				SkipWhitespace(s, state);
				if (state.Index >= s.Length || s[state.Index] != '"')
				{
					throw new JsonParseException($"第 {state.Index} 个字符处期望对象键（字符串）");
				}
				string key = ParseString(s, state);
				SkipWhitespace(s, state);
				if (state.Index >= s.Length || s[state.Index] != ':')
				{
					throw new JsonParseException($"第 {state.Index} 个字符处期望 ':'");
				}
				state.Index++;
				JsonValue value = ParseValue(s, state, depth + 1);
				jsonValue.Set(key, value);
				SkipWhitespace(s, state);
				if (state.Index >= s.Length)
				{
					throw new JsonParseException("对象未闭合");
				}
				if (s[state.Index] != ',')
				{
					break;
				}
				state.Index++;
			}
			if (s[state.Index] == '}')
			{
				state.Index++;
				return jsonValue;
			}
			throw new JsonParseException($"第 {state.Index} 个字符处期望 ',' 或 '}}'");
		}

		private static JsonValue ParseArray(string s, ParserState state, int depth)
		{
			JsonValue jsonValue = NewArray();
			state.Index++;
			SkipWhitespace(s, state);
			if (state.Index < s.Length && s[state.Index] == ']')
			{
				state.Index++;
				return jsonValue;
			}
			while (true)
			{
				jsonValue.Add(ParseValue(s, state, depth + 1));
				SkipWhitespace(s, state);
				if (state.Index >= s.Length)
				{
					throw new JsonParseException("数组未闭合");
				}
				if (s[state.Index] != ',')
				{
					break;
				}
				state.Index++;
			}
			if (s[state.Index] == ']')
			{
				state.Index++;
				return jsonValue;
			}
			throw new JsonParseException($"第 {state.Index} 个字符处期望 ',' 或 ']'");
		}

		private static string ParseString(string s, ParserState state)
		{
			state.Index++;
			StringBuilder stringBuilder = new StringBuilder(32);
			while (state.Index < s.Length)
			{
				char c = s[state.Index++];
				switch (c)
				{
				case '"':
					return stringBuilder.ToString();
				default:
					stringBuilder.Append(c);
					break;
				case '\\':
				{
					if (state.Index >= s.Length)
					{
						throw new JsonParseException("转义序列不完整");
					}
					char c2 = s[state.Index++];
					switch (c2)
					{
					case '"':
						stringBuilder.Append('"');
						break;
					case '\\':
						stringBuilder.Append('\\');
						break;
					case '/':
						stringBuilder.Append('/');
						break;
					case 'b':
						stringBuilder.Append('\b');
						break;
					case 'f':
						stringBuilder.Append('\f');
						break;
					case 'n':
						stringBuilder.Append('\n');
						break;
					case 'r':
						stringBuilder.Append('\r');
						break;
					case 't':
						stringBuilder.Append('\t');
						break;
					case 'u':
					{
						if (state.Index + 4 > s.Length)
						{
							throw new JsonParseException("\\u 转义不完整");
						}
						int num = 0;
						for (int i = 0; i < 4; i++)
						{
							int num2 = HexDigit(s[state.Index + i]);
							if (num2 < 0)
							{
								throw new JsonParseException($"\\u 转义含非法十六进制字符 '{s[state.Index + i]}'");
							}
							num = (num << 4) | num2;
						}
						state.Index += 4;
						stringBuilder.Append((char)num);
						break;
					}
					default:
						throw new JsonParseException($"未知转义序列 '\\{c2}'");
					}
					break;
				}
				}
			}
			throw new JsonParseException("字符串未闭合");
		}

		private static int HexDigit(char c)
		{
			if (c >= '0' && c <= '9')
			{
				return c - 48;
			}
			if (c >= 'a' && c <= 'f')
			{
				return c - 97 + 10;
			}
			if (c >= 'A' && c <= 'F')
			{
				return c - 65 + 10;
			}
			return -1;
		}

		private static double ParseNumber(string s, ParserState state)
		{
			int index = state.Index;
			if (state.Index < s.Length && (s[state.Index] == '-' || s[state.Index] == '+'))
			{
				state.Index++;
			}
			while (state.Index < s.Length && (char.IsDigit(s[state.Index]) || s[state.Index] == '.' || s[state.Index] == 'e' || s[state.Index] == 'E' || ((s[state.Index] == '-' || s[state.Index] == '+') && (s[state.Index - 1] == 'e' || s[state.Index - 1] == 'E'))))
			{
				state.Index++;
			}
			string text = s.Substring(index, state.Index - index);
			if (text.Length == 0 || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
			{
				throw new JsonParseException($"第 {index} 个字符处不是合法数字：'{text}'");
			}
			return result;
		}

		private static void Expect(string s, ParserState state, string literal)
		{
			if (state.Index + literal.Length > s.Length || string.CompareOrdinal(s, state.Index, literal, 0, literal.Length) != 0)
			{
				throw new JsonParseException($"第 {state.Index} 个字符处期望 '{literal}'");
			}
			state.Index += literal.Length;
		}

		private static void SkipWhitespace(string s, ParserState state)
		{
			while (state.Index < s.Length)
			{
				char c = s[state.Index];
				if (c == ' ' || c == '\t' || c == '\n' || c == '\r')
				{
					state.Index++;
					continue;
				}
				break;
			}
		}
	}
	public sealed class JsonParseException : Exception
	{
		public JsonParseException(string message)
			: base(message)
		{
		}
	}
}
