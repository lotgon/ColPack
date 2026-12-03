using System;
using System.IO;

namespace ColPack.Csv
{
    /// <summary>
    /// Splits a CSV byte stream into records and fields without copying: RFC 4180 quoting (a field that starts with a
    /// quote runs to the next lone quote, <c>""</c> inside it is one quote, and it may hold delimiters and line breaks),
    /// records ended by LF or CR LF. The current record's bytes stay valid until the next <see cref="Read"/>.
    /// It does not judge the text: <see cref="CsvCell"/> and the round trip of the packer do.
    /// </summary>
    internal sealed class CsvRecordReader
    {
        private readonly Stream _stream;
        private readonly byte _delimiter;
        private byte[] _buffer = new byte[1 << 22];
        private int _start, _end;
        private bool _eof;

        private int[] _fieldStart = new int[16];
        private int[] _fieldEnd = new int[16];
        private bool[] _fieldQuoted = new bool[16];


        public CsvRecordReader(Stream stream, byte delimiter)
        {
            _stream = stream;
            _delimiter = delimiter;
        }


        /// <summary>The 1-based line number where the current record starts.</summary>
        public long Line { get; private set; }

        public int FieldCount { get; private set; }

        /// <summary>The current record without its line break.</summary>
        public ReadOnlySpan<byte> Record => _buffer.AsSpan(RecordStart, RecordLength);

        /// <summary>The current record's line break: 0 none (the end of the input), 1 LF, 2 CR LF.</summary>
        public int Newline { get; private set; }

        /// <summary>The bytes of field <paramref name="i"/> as they appear, quotes included.</summary>
        public ReadOnlySpan<byte> Raw(int i) => _buffer.AsSpan(_fieldStart[i], _fieldEnd[i] - _fieldStart[i]);

        public bool Quoted(int i) => _fieldQuoted[i];

        private int RecordStart { get; set; }

        private int RecordLength { get; set; }

        private long _nextLine = 1;


        /// <summary>Skips a UTF-8 byte order mark at the very start; true when there was one.</summary>
        public bool SkipBom()
        {
            Fill(3);
            if (_end - _start >= 3 && _buffer[_start] == 0xEF && _buffer[_start + 1] == 0xBB && _buffer[_start + 2] == 0xBF)
            {
                _start += 3;
                return true;
            }
            return false;
        }

        /// <summary>Reads the next record; false at the end of the input (an empty remainder is no record).</summary>
        public bool Read()
        {
            int scan = _start;
            int state = 0; // 0 field start, 1 unquoted, 2 inside quotes, 3 quote seen inside quotes
            int field = 0;
            int fieldStart = _start;
            long lines = 0;
            FieldCount = 0;

            while (true)
            {
                if (scan >= _end)
                {
                    if (_eof)
                    {
                        if (scan == _start)
                            return false;

                        EndField(field, fieldStart, scan, state);
                        Finish(scan, newline: 0, lines);
                        return true;
                    }

                    int shift = Compact();
                    scan -= shift;
                    fieldStart -= shift;
                    for (int f = 0; f < field; f++)
                    {
                        _fieldStart[f] -= shift;
                        _fieldEnd[f] -= shift;
                    }
                    Fill(scan - _start + 1);
                    continue;
                }

                byte b = _buffer[scan];

                switch (state)
                {
                    case 0:
                        if (b == '"')
                        {
                            state = 2;
                            scan++;
                            continue;
                        }
                        state = 1;
                        goto case 1;

                    case 1:
                        if (b == _delimiter)
                        {
                            EndField(field++, fieldStart, scan, state);
                            fieldStart = scan + 1;
                            state = 0;
                        }
                        else if (b == '\n')
                        {
                            bool crlf = scan > fieldStart && _buffer[scan - 1] == '\r';
                            EndField(field, fieldStart, crlf ? scan - 1 : scan, state);
                            Finish(scan, crlf ? 2 : 1, lines);
                            return true;
                        }
                        scan++;
                        continue;

                    case 2:
                        if (b == '"')
                            state = 3;
                        else if (b == '\n')
                            lines++;
                        scan++;
                        continue;

                    default: // a quote inside quotes: an escaped quote, or the end of the quoted part
                        if (b == '"')
                        {
                            state = 2;
                            scan++;
                            continue;
                        }
                        if (b == _delimiter || b == '\n')
                        {
                            state = 1;
                            goto case 1;
                        }
                        // Text after the closing quote: not RFC 4180; keep the field as it is (it can only be stored raw).
                        state = 1;
                        scan++;
                        continue;
                }

                void EndField(int index, int start, int end, int finalState)
                {
                    if (index >= _fieldStart.Length)
                    {
                        Array.Resize(ref _fieldStart, index * 2);
                        Array.Resize(ref _fieldEnd, index * 2);
                        Array.Resize(ref _fieldQuoted, index * 2);
                    }

                    _fieldStart[index] = start;
                    _fieldEnd[index] = end;
                    _fieldQuoted[index] = end > start && _buffer[start] == '"';
                    FieldCount = index + 1;
                }
            }
        }

        private void Finish(int newlineAt, int newline, long innerLines)
        {
            RecordStart = _start;
            RecordLength = (newline == 2 ? newlineAt - 1 : newlineAt) - _start;
            Newline = newline;
            _start = newline == 0 ? newlineAt : newlineAt + 1;
            Line = _nextLine;
            _nextLine += 1 + innerLines;
        }

        // Moves the unread bytes to the start of the buffer; returns how far they moved.
        private int Compact()
        {
            int shift = _start;
            if (shift > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= shift;
                _start = 0;
            }
            return shift;
        }

        // Reads until at least `needed` unread bytes are buffered or the input ends.
        private void Fill(int needed)
        {
            if (_end - _start >= needed || _eof)
                return;

            if (_start > 0)
                Compact();

            if (needed > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(needed, _buffer.Length * 2));

            while (_end - _start < needed && !_eof)
            {
                if (_end == _buffer.Length)
                    Array.Resize(ref _buffer, _buffer.Length * 2);

                int n = _stream.Read(_buffer, _end, _buffer.Length - _end);
                if (n <= 0)
                    _eof = true;
                else
                    _end += n;
            }
        }
    }
}
