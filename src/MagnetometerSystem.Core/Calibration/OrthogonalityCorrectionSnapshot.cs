using System.Security.Cryptography;
using System.Text.Json;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Calibration;

/// <summary>冻结一次批量改正的计算参数和通道映射；版本身份不随界面选择或配置编辑改变。</summary>
public sealed class OrthogonalityCorrectionSnapshot
{
    private readonly OrthogonalityParams _first;
    private readonly OrthogonalityParams? _second;
    private readonly int[] _firstChannels;
    private readonly int[]? _secondChannels;

    public string VersionId { get; }

    public OrthogonalityCorrectionSnapshot(OrthogonalityParams first, OrthogonalityParams? second,
        IReadOnlyList<int> firstChannels, IReadOnlyList<int>? secondChannels = null)
    {
        ArgumentNullException.ThrowIfNull(first);
        first.Validate();
        second?.Validate();
        _first = first.CopyForCorrection();
        _second = second?.CopyForCorrection();
        var other = OrthogonalityCorrector.ResolveSecond(_first, _second);
        if ((other is null) != (secondChannels is null))
            throw new ArgumentException("第二组参数与通道映射必须同时提供。");
        _firstChannels = firstChannels.ToArray();
        _secondChannels = secondChannels?.ToArray();
        if (_first.Joint != null && (_firstChannels.Length != 3 || _secondChannels!.Length != 3 ||
            _firstChannels.Concat(_secondChannels).Where(c => c >= 0).Distinct().Count() != 6))
            throw new ArgumentException("联合改正需要两组三轴映射，通道不得重叠。");

        // 保留独立配置既有的序列化顺序与版本标识。联合计算额外冻结参考场和对齐变换。
        var groups = new
        {
            First = new { _first.Id, _first.Unit, _first.Offset, _first.CompensationMatrix, Channels = _firstChannels },
            Second = other == null ? null : new { other.Id, other.Unit, other.Offset, other.CompensationMatrix, Channels = _secondChannels }
        };
        var payload = _first.Joint is { } joint
            ? JsonSerializer.SerializeToUtf8Bytes(new { groups, joint.ReferenceField, joint.Rotation, joint.Translation })
            : JsonSerializer.SerializeToUtf8Bytes(groups);
        var fingerprint = Convert.ToHexString(SHA256.HashData(payload));
        static string Group(OrthogonalityParams profile, int[] channels) =>
            $"{Uri.EscapeDataString(profile.Id)}[{string.Join(",", channels)}]";
        var kind = _first.Joint == null ? "ortho-v1" : "ortho-joint-v1";
        VersionId = $"{kind}|{Group(_first, _firstChannels)}|{(other == null ? "none" : Group(other, _secondChannels!))}|{fingerprint}";
    }

    public async Task<IReadOnlyList<CorrectedReading>> ApplyBatchAsync(OrthogonalityCorrector corrector,
        IReadOnlyList<MagnetometerReading> readings, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = await corrector.ApplyBatchAsync(_first, _second, readings,
            _firstChannels, _secondChannels, progress, cancellationToken);
        return readings.Select((reading, i) => CorrectedReading.FromOriginal(
            reading, result.CorrectedReadings[i].ChannelValues, VersionId)).ToArray();
    }

    /// <summary>旧的纯配置 ID 原样保留，新版本显示两组 ID、映射和短指纹。</summary>
    public static string DisplayName(string versionId)
    {
        var parts = versionId.Split('|');
        if (parts.Length != 4 || parts[0] is not ("ortho-v1" or "ortho-joint-v1") || parts[3].Length != 64)
            return $"旧配置：{versionId}";
        var second = parts[2] == "none" ? "" : $" + 第二组 {Uri.UnescapeDataString(parts[2])}";
        var prefix = parts[0] == "ortho-joint-v1" ? "联合 · " : "";
        return $"{prefix}第一组 {Uri.UnescapeDataString(parts[1])}{second} · {parts[3][..12]}";
    }
}
