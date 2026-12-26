using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using ReaderCollector.Application.Models;

namespace ReaderCollector.Infrastructure.SqlServer;

public sealed class PanelTraceDataReader : DbDataReader
{
    public static readonly string[] ColumnNames =
    [
        "MAIN_EQP_ID",
        "MAIN_EQP_NAME",
        "SUB_EQP_ID",
        "SUB_EQP_NAME",
        "DATE_TIME",
        "LOT_ID",
        "PANEL_ID",
        "SLICE_TYPE",
        "TRACE_TYPE",
        "ID"
    ];

    private readonly IReadOnlyList<PanelTraceRecord> _records;
    private readonly bool _useUtcDateTime;

    private int _index = -1;
    private string _currentId = string.Empty;
    private DateTime _currentDateTime;
    private bool _closed;

    public PanelTraceDataReader(IReadOnlyList<PanelTraceRecord> records, bool useUtcDateTime = false)
    {
        _records = records ?? throw new ArgumentNullException(nameof(records));
        _useUtcDateTime = useUtcDateTime;
    }

    public override int FieldCount => ColumnNames.Length;

    public override bool HasRows => _records.Count > 0;

    public override bool IsClosed => _closed;

    public override int RecordsAffected => -1;

    public override int Depth => 0;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool Read()
    {
        if (_closed)
        {
            return false;
        }

        var nextIndex = _index + 1;
        if (nextIndex >= _records.Count)
        {
            _index = _records.Count;
            return false;
        }

        _index = nextIndex;
        var current = _records[_index];
        _currentId = string.IsNullOrWhiteSpace(current.Id) ? Guid.NewGuid().ToString("D") : current.Id;
        var effectiveTimestamp = current.DateTime == default ? DateTimeOffset.Now : current.DateTime;
        _currentDateTime = _useUtcDateTime ? effectiveTimestamp.UtcDateTime : effectiveTimestamp.LocalDateTime;
        return true;
    }

    public override bool NextResult() => false;

    public override string GetName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return ColumnNames[ordinal];
    }

    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        for (var i = 0; i < ColumnNames.Length; i++)
        {
            if (string.Equals(ColumnNames[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new IndexOutOfRangeException($"Column '{name}' does not exist in PanelTraceDataReader.");
    }

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return ordinal == 4 ? typeof(DateTime) : typeof(string);
    }

    public override string GetDataTypeName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return ordinal == 4 ? "datetime2" : "nvarchar";
    }

    public override bool IsDBNull(int ordinal)
    {
        ValidateCurrentRow();
        ValidateOrdinal(ordinal);
        return false;
    }

    public override object GetValue(int ordinal)
    {
        var record = GetCurrentRecord();
        return ordinal switch
        {
            0 => record.MainEqpId ?? string.Empty,
            1 => record.MainEqpName ?? string.Empty,
            2 => record.SubEqpId ?? string.Empty,
            3 => record.SubEqpName ?? string.Empty,
            4 => _currentDateTime,
            5 => record.LotId ?? string.Empty,
            6 => record.PanelId ?? string.Empty,
            7 => record.SliceType ?? string.Empty,
            8 => record.TraceType ?? string.Empty,
            9 => _currentId,
            _ => throw new IndexOutOfRangeException($"Invalid column ordinal {ordinal}.")
        };
    }

    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    public override string GetString(int ordinal)
    {
        if (ordinal == 4)
        {
            throw new InvalidCastException("Column DATE_TIME is of type DateTime, not String.");
        }

        return (string)GetValue(ordinal);
    }

    public override DateTime GetDateTime(int ordinal)
    {
        if (ordinal != 4)
        {
            throw new InvalidCastException($"Column '{GetName(ordinal)}' is of type String, not DateTime.");
        }

        ValidateCurrentRow();
        return _currentDateTime;
    }

    public override Guid GetGuid(int ordinal)
    {
        if (ordinal == 9)
        {
            return Guid.Parse(GetString(ordinal));
        }

        throw new InvalidCastException($"Column '{GetName(ordinal)}' cannot be read as Guid.");
    }

    public override bool GetBoolean(int ordinal) => throw new InvalidCastException();
    public override byte GetByte(int ordinal) => throw new InvalidCastException();
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new InvalidCastException();
    public override char GetChar(int ordinal) => throw new InvalidCastException();
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new InvalidCastException();
    public override decimal GetDecimal(int ordinal) => throw new InvalidCastException();
    public override double GetDouble(int ordinal) => throw new InvalidCastException();
    public override float GetFloat(int ordinal) => throw new InvalidCastException();
    public override short GetInt16(int ordinal) => throw new InvalidCastException();
    public override int GetInt32(int ordinal) => throw new InvalidCastException();
    public override long GetInt64(int ordinal) => throw new InvalidCastException();

    public override IEnumerator GetEnumerator() => new ReaderEnumerator(this);

    public override void Close()
    {
        _closed = true;
    }

    protected override void Dispose(bool disposing)
    {
        _closed = true;
        base.Dispose(disposing);
    }

    private PanelTraceRecord GetCurrentRecord()
    {
        ValidateCurrentRow();
        return _records[_index];
    }

    private void ValidateCurrentRow()
    {
        if (_closed)
        {
            throw new InvalidOperationException("PanelTraceDataReader is closed.");
        }

        if (_index < 0 || _index >= _records.Count)
        {
            throw new InvalidOperationException("No current row is available in PanelTraceDataReader.");
        }
    }

    private static void ValidateOrdinal(int ordinal)
    {
        if ((uint)ordinal >= (uint)ColumnNames.Length)
        {
            throw new IndexOutOfRangeException($"Invalid column ordinal {ordinal}.");
        }
    }

    private sealed class ReaderEnumerator : IEnumerator
    {
        private readonly PanelTraceDataReader _reader;

        public ReaderEnumerator(PanelTraceDataReader reader)
        {
            _reader = reader;
        }

        public object Current => _reader;

        public bool MoveNext() => _reader.Read();

        public void Reset() => throw new NotSupportedException();
    }
}
