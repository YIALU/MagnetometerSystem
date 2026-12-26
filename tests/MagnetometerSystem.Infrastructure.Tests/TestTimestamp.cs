using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>测试用的时间戳签发者：对一个请求签出 RFC 3161 答复，可以故意给出不符的随机数或摘要。</summary>
internal sealed record TestTimestamp(byte[] Query, X509Certificate2 Signer, DateTimeOffset Time)
{
    public byte[]? Nonce { get; init; }
    public byte[]? Hash { get; init; }
    public bool OmitNonce { get; init; }

    public byte[] Encode()
    {
        if (!Rfc3161TimestampRequest.TryDecode(Query, out var request, out _)) throw new CryptographicException("bad query");
        // 只精确到秒，与多数真实服务相同。
        var time = new DateTimeOffset(Time.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        ReadOnlyMemory<byte>? nonce = OmitNonce ? null : Nonce ?? request.GetNonce();
        var info = new Rfc3161TimestampTokenInfo(new Oid("1.2.3.4"), request.HashAlgorithmId, Hash ?? request.GetMessageHash(),
            new byte[] { 1 }, time, nonce: nonce);

        var cms = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), info.Encode()));
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, Signer)
        { IncludeOption = X509IncludeOption.EndCertOnly, DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1") };
        // SigningCertificateV2：写明是哪一张证书签的名，RFC 3161 要求必须有。
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence()) using (writer.PushSequence()) using (writer.PushSequence())
            writer.WriteOctetString(SHA256.HashData(Signer.RawData));
        signer.SignedAttributes.Add(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), writer.Encode()));
        cms.ComputeSignature(signer);
        return Response(0, cms.Encode());
    }

    /// <summary>对方拒绝：状态 2，没有时间戳。</summary>
    public static byte[] Rejected() => Response(2, null);

    private static byte[] Response(int status, byte[]? token)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence()) writer.WriteInteger(status);
            if (token is not null) writer.WriteEncodedValue(token);
        }
        return writer.Encode();
    }
}
