using System.Buffers;
using System.Text;
using System.Text.Json;

namespace SData.Ingest.Services;

/// <summary>在一个请求内复用写出器和缓冲，每份文档在重置前复制为独立字符串.</summary>
internal sealed class OtlpJsonOutput : IDisposable
{
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private Utf8JsonWriter? _writer;

    public Utf8JsonWriter BeginDocument()
    {
        if (_writer == null)
        {
            _writer = new Utf8JsonWriter(_buffer);
        }
        else
        {
            _buffer.ResetWrittenCount();
            _writer.Reset();
        }

        return _writer;
    }

    public string FinishDocument()
    {
        _writer!.Flush();
        return Encoding.UTF8.GetString(_buffer.WrittenSpan);
    }

    public void Dispose() => _writer?.Dispose();
}
