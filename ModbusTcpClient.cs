using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FactoryST;

/// <summary>
/// Zero-dependency, low-latency Modbus TCP client tailored for Factory I/O's Modbus TCP/IP Server driver.
/// </summary>
public sealed class ModbusTcpClient : IDisposable
{
    private TcpClient? _client;
    private NetworkStream? _stream;
    private ushort _transactionId = 1;
    private readonly object _ioLock = new();

    public bool IsConnected => _client?.Connected ?? false;

    public async Task ConnectAsync(string host, int port, int timeoutMs = 2000)
    {
        Disconnect();

        var client = new TcpClient
        {
            NoDelay = true, // Disable Nagle's algorithm for sub-millisecond PLC scan cycles
            ReceiveTimeout = timeoutMs,
            SendTimeout = timeoutMs
        };

        using var cts = new CancellationTokenSource(timeoutMs);
        await client.ConnectAsync(host, port, cts.Token);

        lock (_ioLock)
        {
            _client = client;
            _stream = client.GetStream();
        }
    }

    public void Disconnect()
    {
        lock (_ioLock)
        {
            try { _stream?.Close(); } catch { }
            try { _client?.Close(); } catch { }
            _stream = null;
            _client = null;
        }
    }

    /// <summary>
    /// Reads digital inputs (FC 02 Discrete Inputs by default, or FC 01 Coils if configured in Factory I/O).
    /// </summary>
    public bool[] ReadDigitalInputs(byte slaveId, ushort startAddress, ushort count, bool useCoils = false)
    {
        byte fc = useCoils ? (byte)0x01 : (byte)0x02;
        byte[] pdu =
        [
            fc,
            (byte)(startAddress >> 8), (byte)(startAddress & 0xFF),
            (byte)(count >> 8), (byte)(count & 0xFF)
        ];

        byte[] resp = Transact(slaveId, pdu);
        if (resp.Length < 2 || resp[0] != fc)
            throw new IOException($"Unexpected Modbus response FC 0x{resp[0]:X2}");

        int byteCount = resp[1];
        var result = new bool[count];
        for (int i = 0; i < count; i++)
        {
            int byteIdx = i / 8;
            int bitIdx = i % 8;
            if (byteIdx < byteCount && (2 + byteIdx) < resp.Length)
                result[i] = ((resp[2 + byteIdx] >> bitIdx) & 1) != 0;
        }
        return result;
    }

    /// <summary>
    /// Reads analog sensor registers (FC 04 Input Registers by default, or FC 03 Holding Registers).
    /// </summary>
    public short[] ReadInputRegisters(byte slaveId, ushort startAddress, ushort count, bool useHolding = false)
    {
        byte fc = useHolding ? (byte)0x03 : (byte)0x04;
        byte[] pdu =
        [
            fc,
            (byte)(startAddress >> 8), (byte)(startAddress & 0xFF),
            (byte)(count >> 8), (byte)(count & 0xFF)
        ];

        byte[] resp = Transact(slaveId, pdu);
        if (resp.Length < 2 || resp[0] != fc)
            throw new IOException($"Unexpected Modbus response FC 0x{resp[0]:X2}");

        var result = new short[count];
        for (int i = 0; i < count; i++)
        {
            int offset = 2 + (i * 2);
            if (offset + 1 < resp.Length)
                result[i] = (short)((resp[offset] << 8) | resp[offset + 1]);
        }
        return result;
    }

    /// <summary>
    /// Writes digital actuator states to Factory I/O Coils (FC 15 / 0x0F).
    /// </summary>
    public void WriteMultipleCoils(byte slaveId, ushort startAddress, ReadOnlySpan<bool> values)
    {
        ushort count = (ushort)values.Length;
        byte byteCount = (byte)((count + 7) / 8);
        byte[] pdu = new byte[6 + byteCount];

        pdu[0] = 0x0F;
        pdu[1] = (byte)(startAddress >> 8);
        pdu[2] = (byte)(startAddress & 0xFF);
        pdu[3] = (byte)(count >> 8);
        pdu[4] = (byte)(count & 0xFF);
        pdu[5] = byteCount;

        for (int i = 0; i < count; i++)
        {
            if (values[i])
                pdu[6 + (i / 8)] |= (byte)(1 << (i % 8));
        }

        byte[] resp = Transact(slaveId, pdu);
        if (resp.Length < 5 || resp[0] != 0x0F)
            throw new IOException($"Modbus WriteMultipleCoils failed (FC 0x{resp[0]:X2})");
    }

    /// <summary>
    /// Writes analog actuator / numeric display values to Factory I/O Holding Registers (FC 16 / 0x10).
    /// </summary>
    public void WriteMultipleRegisters(byte slaveId, ushort startAddress, ReadOnlySpan<short> values)
    {
        ushort count = (ushort)values.Length;
        byte byteCount = (byte)(count * 2);
        byte[] pdu = new byte[6 + byteCount];

        pdu[0] = 0x10;
        pdu[1] = (byte)(startAddress >> 8);
        pdu[2] = (byte)(startAddress & 0xFF);
        pdu[3] = (byte)(count >> 8);
        pdu[4] = (byte)(count & 0xFF);
        pdu[5] = byteCount;

        for (int i = 0; i < count; i++)
        {
            ushort raw = (ushort)values[i];
            pdu[6 + (i * 2)] = (byte)(raw >> 8);
            pdu[6 + (i * 2) + 1] = (byte)(raw & 0xFF);
        }

        byte[] resp = Transact(slaveId, pdu);
        if (resp.Length < 5 || resp[0] != 0x10)
            throw new IOException($"Modbus WriteMultipleRegisters failed (FC 0x{resp[0]:X2})");
    }

    private byte[] Transact(byte slaveId, byte[] pdu)
    {
        lock (_ioLock)
        {
            if (_stream == null || _client == null || !_client.Connected)
                throw new IOException("Not connected to Factory I/O.");

            ushort txId = _transactionId++;
            ushort length = (ushort)(1 + pdu.Length);

            byte[] frame = new byte[7 + pdu.Length];
            frame[0] = (byte)(txId >> 8);
            frame[1] = (byte)(txId & 0xFF);
            frame[2] = 0x00;
            frame[3] = 0x00;
            frame[4] = (byte)(length >> 8);
            frame[5] = (byte)(length & 0xFF);
            frame[6] = slaveId;
            Buffer.BlockCopy(pdu, 0, frame, 7, pdu.Length);

            _stream.Write(frame, 0, frame.Length);

            byte[] mbap = new byte[7];
            ReadExact(_stream, mbap, 0, 7);

            int respLen = (mbap[4] << 8) | mbap[5];
            int pduLen = respLen - 1;
            if (pduLen <= 0 || pduLen > 1024)
                throw new IOException("Invalid Modbus MBAP length.");

            byte[] respPdu = new byte[pduLen];
            ReadExact(_stream, respPdu, 0, pduLen);

            if ((respPdu[0] & 0x80) != 0)
            {
                byte exCode = respPdu.Length > 1 ? respPdu[1] : (byte)0;
                throw new IOException($"Modbus Exception 0x{exCode:X2} on function 0x{respPdu[0] & 0x7F:X2}");
            }

            return respPdu;
        }
    }

    private static void ReadExact(NetworkStream stream, byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, offset + total, count - total);
            if (read == 0)
                throw new IOException("Connection closed by Factory I/O.");
            total += read;
        }
    }

    public void Dispose() => Disconnect();
}