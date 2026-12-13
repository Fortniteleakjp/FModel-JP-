using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Concentus;
using Concentus.Oggfile;
using CSCore;
using CSCore.Codecs.RAW;

namespace FModel.Views.Resources.Controls.Aup;

/// <summary>
/// vgmstream を使わずにその場でデコードできる音声。
/// WAV: MS ADPCM / IMA ADPCM、OPUS: Ogg Opus、WEM: Wwise の PCM / IMA ADPCM / Opus（Ogg 版と Wwise 独自版）。
/// Wwise Vorbis などそれ以外は、これまでどおり vgmstream で WAV にしてから再生する
/// </summary>
public static class NativeAudioDecoder
{
    private const ushort WaveFormatPcm = 0x0001;
    private const ushort WaveFormatAdpcm = 0x0002;
    private const ushort WaveFormatImaAdpcm = 0x0011;
    private const ushort WwisePcm = 0xFFFE;
    private const ushort WwiseOggOpus = 0x3040;
    private const ushort WwiseOpus = 0x3041;
    private const int OpusSampleRate = 48000;

    public static bool CanDecode(byte[] data, string extension) => Decode(data, extension, true) != null;

    /// <summary>デコードできなければ null（呼び出し側は今までの方法にまかせる）</summary>
    public static IWaveSource TryCreate(Stream stream, string extension)
    {
        var start = stream.Position;
        var data = new byte[stream.Length - start];
        stream.ReadExactly(data);
        stream.Position = start;

        return Decode(data, extension, false) is { } decoded
            ? new RawDataReader(new MemoryStream(decoded.Pcm), decoded.Format)
            : null;
    }

    private sealed record Decoded(WaveFormat Format, byte[] Pcm);

    private static readonly Decoded HeaderOnly = new(null, null);

    private static Decoded Decode(byte[] data, string extension, bool headerOnly)
    {
        if (data is not { Length: > 12 }) return null;

        try
        {
            switch (extension?.ToLowerInvariant())
            {
                case "opus":
                    if (!IsOgg(data, 0)) return null;
                    return headerOnly ? HeaderOnly : DecodeOggOpus(data, 0, data.Length);
                case "wav" or "wave" or "wem":
                    return DecodeRiff(data, extension.Equals("wem", StringComparison.OrdinalIgnoreCase), headerOnly);
                default:
                    return null;
            }
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or InvalidDataException or OpusException)
        {
            // 壊れた・想定外のデータは vgmstream などにまかせる
            return null;
        }
    }

    private static Decoded DecodeRiff(byte[] data, bool wem, bool headerOnly)
    {
        var magic = Encoding.ASCII.GetString(data, 0, 4);
        if (magic is not ("RIFF" or "RIFX") || Encoding.ASCII.GetString(data, 8, 4) != "WAVE") return null;
        var bigEndian = magic == "RIFX";

        int fmt = -1, fmtSize = 0, dataOffset = -1, dataSize = 0, seek = -1;
        for (var offset = 12; offset + 8 <= data.Length;)
        {
            var id = Encoding.ASCII.GetString(data, offset, 4);
            var size = (int) ReadU32(data, offset + 4, bigEndian);
            var body = offset + 8;
            switch (id)
            {
                case "fmt ": fmt = body; fmtSize = size; break;
                case "data": dataOffset = body; dataSize = Math.Min(size, data.Length - body); break;
                case "seek": seek = body; break;
            }

            offset = body + size + (size & 1);
        }

        if (fmt < 0 || dataOffset < 0 || fmtSize < 0x10) return null;

        var tag = ReadU16(data, fmt, bigEndian);
        var channels = ReadU16(data, fmt + 0x02, bigEndian);
        var sampleRate = (int) ReadU32(data, fmt + 0x04, bigEndian);
        var blockAlign = ReadU16(data, fmt + 0x0C, bigEndian);
        var bitsPerSample = ReadU16(data, fmt + 0x0E, bigEndian);
        if (channels == 0) return null;

        var body2 = new ReadOnlySpan<byte>(data, dataOffset, dataSize);
        switch (tag)
        {
            // Wwise の PCM（ふつうの WAV の PCM・拡張形式は今までどおり WaveFileReader が読む）
            case WaveFormatPcm or WwisePcm when wem && bitsPerSample == 16:
                return headerOnly ? HeaderOnly : new Decoded(new WaveFormat(sampleRate, 16, channels), Pcm16(body2, bigEndian));
            // Wwise は 0x0002 を IMA ADPCM に使う（vgmstream の wwise.c と同じ判定）
            case WaveFormatAdpcm when wem:
                if (bitsPerSample != 4 || blockAlign != 0x24 * channels) return null;
                return headerOnly ? HeaderOnly : new Decoded(new WaveFormat(sampleRate, 16, channels), DecodeWwiseIma(body2, channels, bigEndian));
            case WaveFormatAdpcm when !bigEndian && fmtSize >= 0x14:
                if (blockAlign < 7 * channels || channels > 2) return null;
                return headerOnly ? HeaderOnly : new Decoded(new WaveFormat(sampleRate, 16, channels), DecodeMsAdpcm(body2, channels, blockAlign, ReadMsAdpcmCoefficients(data, fmt, fmtSize)));
            case WaveFormatImaAdpcm when !wem && !bigEndian:
                if (bitsPerSample != 4 || blockAlign < 4 * channels || blockAlign % (4 * channels) != 0) return null;
                return headerOnly ? HeaderOnly : new Decoded(new WaveFormat(sampleRate, 16, channels), DecodeMsIma(body2, channels, blockAlign));
            case WwiseOggOpus when wem:
                if (!IsOgg(data, dataOffset)) return null;
                return headerOnly ? HeaderOnly : DecodeOggOpus(data, dataOffset, dataSize);
            // Wwise 2019.2.3 以降の Opus: Ogg に包まず、パケットの大きさを seek チャンクに並べている（vgmstream の OPUSWW）
            case WwiseOpus when wem && !bigEndian:
                if (seek < 0 || channels > 2 || fmtSize < 0x24 || data[fmt + 0x23] != 0) return null;
                return headerOnly ? HeaderOnly : DecodeWwiseOpus(data, fmt, seek, body2, channels);
            default:
                return null;
        }
    }

    #region PCM

    private static byte[] Pcm16(ReadOnlySpan<byte> data, bool bigEndian)
    {
        var pcm = data[..(data.Length & ~1)].ToArray();
        if (bigEndian)
        {
            for (var i = 0; i < pcm.Length; i += 2)
                (pcm[i], pcm[i + 1]) = (pcm[i + 1], pcm[i]);
        }

        return pcm;
    }

    #endregion

    #region IMA ADPCM

    private static readonly int[] ImaIndexTable = [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8];

    private static readonly int[] ImaStepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552,
        1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487,
        12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ];

    /// <param name="multiply">Wwise は掛け算で差分を出す（vgmstream の std_ima_expand_nibble_mul）。MS IMA はシフトと足し算</param>
    private static short ExpandIma(int nibble, ref int sample, ref int index, bool multiply)
    {
        var step = ImaStepTable[index];
        int delta;
        if (multiply)
        {
            delta = ((nibble & 7) * 2 + 1) * step >> 3;
        }
        else
        {
            delta = step >> 3;
            if ((nibble & 4) != 0) delta += step;
            if ((nibble & 2) != 0) delta += step >> 1;
            if ((nibble & 1) != 0) delta += step >> 2;
        }

        sample = Math.Clamp((nibble & 8) != 0 ? sample - delta : sample + delta, short.MinValue, short.MaxValue);
        index = Math.Clamp(index + ImaIndexTable[nibble], 0, 88);
        return (short) sample;
    }

    /// <summary>
    /// Wwise の IMA ADPCM: 0x24 バイトのチャンネル別ブロックが並ぶ。先頭 4 バイトが見出し（サンプル・インデックス）で、
    /// 続く 32 バイトの下位ニブルから順に読む。ブロックの最後のニブルは使わない（1 ブロック 64 サンプル）
    /// </summary>
    private static byte[] DecodeWwiseIma(ReadOnlySpan<byte> data, int channels, bool bigEndian)
    {
        const int blockSize = 0x24, blockSamples = (blockSize - 4) * 2;
        var frames = data.Length / (blockSize * channels);
        var output = new short[frames * blockSamples * channels];
        for (var frame = 0; frame < frames; frame++)
        {
            for (var channel = 0; channel < channels; channel++)
            {
                var block = data.Slice((frame * channels + channel) * blockSize, blockSize);
                int sample = bigEndian ? BinaryPrimitives.ReadInt16BigEndian(block) : BinaryPrimitives.ReadInt16LittleEndian(block);
                var index = Math.Clamp((int) (sbyte) block[2], 0, 88);
                var outBase = frame * blockSamples * channels + channel;
                output[outBase] = (short) sample;
                for (var i = 1; i < blockSamples; i++)
                {
                    var b = block[4 + (i - 1) / 2];
                    var nibble = ((i - 1) & 1) != 0 ? b >> 4 : b & 0xF;
                    output[outBase + i * channels] = ExpandIma(nibble, ref sample, ref index, true);
                }
            }
        }

        return ToBytes(output);
    }

    /// <summary>MS IMA ADPCM: チャンネルごとの 4 バイトの見出しの後、4 バイト（8 サンプル）ずつチャンネルが交互に並ぶ</summary>
    private static byte[] DecodeMsIma(ReadOnlySpan<byte> data, int channels, int blockAlign)
    {
        var blockSamples = (blockAlign / channels - 4) * 2 + 1;
        var output = new List<short>(data.Length / blockAlign * blockSamples * channels);
        var block = new short[blockSamples * channels];
        for (var offset = 0; offset + blockAlign <= data.Length; offset += blockAlign)
        {
            var bytes = data.Slice(offset, blockAlign);
            var samples = new int[channels];
            var indices = new int[channels];
            for (var channel = 0; channel < channels; channel++)
            {
                samples[channel] = BinaryPrimitives.ReadInt16LittleEndian(bytes[(channel * 4)..]);
                indices[channel] = Math.Clamp((int) bytes[channel * 4 + 2], 0, 88);
                block[channel] = (short) samples[channel];
            }

            var position = 4 * channels;
            for (var group = 0; position < blockAlign; group++)
            {
                for (var channel = 0; channel < channels; channel++, position += 4)
                {
                    for (var i = 0; i < 8; i++)
                    {
                        var b = bytes[position + i / 2];
                        var nibble = (i & 1) != 0 ? b >> 4 : b & 0xF;
                        block[(1 + group * 8 + i) * channels + channel] = ExpandIma(nibble, ref samples[channel], ref indices[channel], false);
                    }
                }
            }

            output.AddRange(block);
        }

        return ToBytes(output.ToArray());
    }

    #endregion

    #region MS ADPCM

    private static readonly int[] MsAdpcmAdaptation = [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];
    private static readonly short[] MsAdpcmDefaultCoefficients = [256, 0, 512, -256, 0, 0, 192, 64, 240, 0, 460, -208, 392, -232];

    private static short[] ReadMsAdpcmCoefficients(byte[] data, int fmt, int fmtSize)
    {
        // 0x10: 追加分の大きさ、0x12: ブロックのサンプル数、0x14: 係数の数、0x16 から係数の組
        var count = fmtSize >= 0x16 ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(fmt + 0x14)) : 0;
        if (count < 7 || fmtSize < 0x16 + count * 4) return MsAdpcmDefaultCoefficients;

        var coefficients = new short[count * 2];
        for (var i = 0; i < coefficients.Length; i++)
            coefficients[i] = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(fmt + 0x16 + i * 2));
        return coefficients;
    }

    /// <summary>
    /// MS ADPCM: 見出し（予測子・デルタ・サンプル 1・サンプル 2 をチャンネル順）の後、上位ニブルからチャンネル交互に並ぶ。
    /// 見出しのサンプルはサンプル 2、サンプル 1 の順に出す
    /// </summary>
    private static byte[] DecodeMsAdpcm(ReadOnlySpan<byte> data, int channels, int blockAlign, short[] coefficients)
    {
        var output = new List<short>(data.Length * 2);
        for (var offset = 0; offset < data.Length; offset += blockAlign)
        {
            var bytes = data.Slice(offset, Math.Min(blockAlign, data.Length - offset));
            if (bytes.Length < 7 * channels) break;

            Span<int> c1 = stackalloc int[2], c2 = stackalloc int[2], delta = stackalloc int[2], s1 = stackalloc int[2], s2 = stackalloc int[2];
            for (var channel = 0; channel < channels; channel++)
            {
                var predictor = Math.Min(bytes[channel], coefficients.Length / 2 - 1);
                c1[channel] = coefficients[predictor * 2];
                c2[channel] = coefficients[predictor * 2 + 1];
                delta[channel] = BinaryPrimitives.ReadInt16LittleEndian(bytes[(channels + channel * 2)..]);
                s1[channel] = BinaryPrimitives.ReadInt16LittleEndian(bytes[(channels * 3 + channel * 2)..]);
                s2[channel] = BinaryPrimitives.ReadInt16LittleEndian(bytes[(channels * 5 + channel * 2)..]);
            }

            for (var channel = 0; channel < channels; channel++) output.Add((short) s2[channel]);
            for (var channel = 0; channel < channels; channel++) output.Add((short) s1[channel]);

            var channelIndex = 0;
            for (var position = 7 * channels; position < bytes.Length; position++)
            {
                foreach (var nibble in (ReadOnlySpan<int>) [bytes[position] >> 4, bytes[position] & 0xF])
                {
                    var channel = channelIndex;
                    var predicted = (s1[channel] * c1[channel] + s2[channel] * c2[channel]) >> 8;
                    predicted += ((nibble & 8) != 0 ? nibble - 16 : nibble) * delta[channel];
                    predicted = Math.Clamp(predicted, short.MinValue, short.MaxValue);
                    s2[channel] = s1[channel];
                    s1[channel] = predicted;
                    delta[channel] = Math.Max(MsAdpcmAdaptation[nibble] * delta[channel] >> 8, 16);
                    output.Add((short) predicted);
                    channelIndex = (channelIndex + 1) % channels;
                }
            }
        }

        return ToBytes(output.ToArray());
    }

    #endregion

    #region Opus

    private static bool IsOgg(byte[] data, int offset) => data.Length >= offset + 4 && Encoding.ASCII.GetString(data, offset, 4) == "OggS";

    private static Decoded DecodeOggOpus(byte[] data, int offset, int size)
    {
        // OpusHead（最初のページのパケット）の 9 バイト目がチャンネル数、10 バイト目から先頭で捨てるサンプル数。ページの見出しは 27 バイトと区切り表
        var head = offset + 27 + data[offset + 26];
        var channels = Math.Max(1, (int) data[head + 9]);
        var preSkip = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(head + 10));

        var decoder = OpusCodecFactory.CreateDecoder(OpusSampleRate, channels);
        var reader = new OpusOggReadStream(decoder, new MemoryStream(data, offset, size));
        var output = new List<short>();
        while (reader.HasNextPacket)
        {
            if (reader.DecodeNextPacket() is { } packet)
                output.AddRange(packet);
        }

        // 最後のページのグラニュール位置が、先頭で捨てる分を含めた全サンプル数（RFC 7845）
        var total = output.Count / channels;
        var lastPage = new ReadOnlySpan<byte>(data, offset, size).LastIndexOf("OggS"u8);
        if (lastPage >= 0 && lastPage + 14 <= size)
            total = (int) Math.Clamp(BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset + lastPage + 6)), 0, total);

        var start = Math.Min(preSkip, total);
        return new Decoded(new WaveFormat(OpusSampleRate, 16, channels), ToBytes(output.GetRange(start * channels, (total - start) * channels).ToArray()));
    }

    private static Decoded DecodeWwiseOpus(byte[] data, int fmt, int seek, ReadOnlySpan<byte> body, int channels)
    {
        // fmt: 0x18 サンプル数、0x1C パケット数、0x20 先頭で捨てるサンプル数（vgmstream の wwise.c と同じ）
        var totalSamples = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(fmt + 0x18));
        var packetCount = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(fmt + 0x1C));
        var skip = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(fmt + 0x20));

        var decoder = OpusCodecFactory.CreateDecoder(OpusSampleRate, channels);
        var frame = new short[5760 * channels];
        var output = new List<short>();
        var position = 0;
        for (var i = 0; i < packetCount && position < body.Length; i++)
        {
            var size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(seek + i * 2));
            var packet = body.Slice(position, Math.Min(size, body.Length - position));
            position += size;
            var decoded = decoder.Decode(packet, frame, frame.Length / channels);
            output.AddRange(frame.AsSpan(0, decoded * channels));
        }

        var start = Math.Min(skip * channels, output.Count);
        var count = totalSamples > 0 ? Math.Min(totalSamples * channels, output.Count - start) : output.Count - start;
        return new Decoded(new WaveFormat(OpusSampleRate, 16, channels), ToBytes(output.GetRange(start, count).ToArray()));
    }

    #endregion

    private static byte[] ToBytes(short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static ushort ReadU16(byte[] data, int offset, bool bigEndian) => bigEndian
        ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset))
        : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));

    private static uint ReadU32(byte[] data, int offset, bool bigEndian) => bigEndian
        ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset))
        : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
}
