using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Protocol.Tests;

public class PairingCryptoTests
{
    private static byte[] Seq(int start) => Enumerable.Range(start, 32).Select(i => (byte)i).ToArray();

    private static readonly byte[] Nonce = Seq(0x00);
    private static readonly byte[] FpPhone = Seq(0xa0);
    private static readonly byte[] FpPc = Seq(0x40);

    [Fact]
    public void Proof_MatchesSpecVector()
    {
        var proof = PairingCrypto.ComputeProof("123456", Nonce, FpPhone, FpPc);
        Assert.Equal("G+EoWGK+tJX6Eooemlpjg4Aon9PmOFPOZQx1DhdzXZ4=", Convert.ToBase64String(proof));
    }

    [Fact]
    public void ServerProof_MatchesSpecVector()
    {
        var sp = PairingCrypto.ComputeServerProof("123456", Nonce, FpPhone, FpPc);
        Assert.Equal("KSrUeW2U04YT6vil2vM65vl9iHqfIqfIyl8nRzNcFsI=", Convert.ToBase64String(sp));
    }

    [Fact]
    public void VerifyServerProof_AcceptsOnlyCorrect()
    {
        Assert.True(PairingCrypto.VerifyServerProof("KSrUeW2U04YT6vil2vM65vl9iHqfIqfIyl8nRzNcFsI=", "123456", Nonce, FpPhone, FpPc));
        Assert.False(PairingCrypto.VerifyServerProof("KSrUeW2U04YT6vil2vM65vl9iHqfIqfIyl8nRzNcFsI=", "123457", Nonce, FpPhone, FpPc));
        // Proof klienta nie może zastąpić proof serwera (inne etykiety).
        Assert.False(PairingCrypto.VerifyServerProof("G+EoWGK+tJX6Eooemlpjg4Aon9PmOFPOZQx1DhdzXZ4=", "123456", Nonce, FpPhone, FpPc));
        Assert.False(PairingCrypto.VerifyServerProof("to nie base64!", "123456", Nonce, FpPhone, FpPc));
        Assert.False(PairingCrypto.VerifyServerProof(null, "123456", Nonce, FpPhone, FpPc));
        Assert.False(PairingCrypto.VerifyServerProof("AAAA", "123456", Nonce, FpPhone, FpPc));
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 123 456 ", "123456")]
    [InlineData("123-456", "123456")]
    [InlineData("12345", null)]
    [InlineData("1234567", null)]
    [InlineData("12a456", null)]
    [InlineData(null, null)]
    public void NormalizePin(string? input, string? expected) => Assert.Equal(expected, PairingCrypto.NormalizePin(input));

    [Fact]
    public void FingerprintFormatting()
    {
        var fp = new byte[] { 0xAB, 0x01, 0xFF };
        Assert.Equal("ab01ff", PairingCrypto.ToHex(fp));
        Assert.Equal("AB:01:FF", PairingCrypto.ToDisplay(fp));
        Assert.Equal(32, PairingCrypto.Fingerprint(new byte[] { 1, 2, 3 }).Length);
    }
}

public class AnnexBTests
{
    [Fact]
    public void Split_MixedStartCodes()
    {
        byte[] data = { 0, 0, 0, 1, 0x67, 1, 2, 0, 0, 1, 0x68, 3, 0, 0, 0, 1, 0x65, 9, 9, 9 };
        var nals = AnnexB.Split(data);
        Assert.Equal(3, nals.Count);
        Assert.Equal(new byte[] { 0x67, 1, 2 }, nals[0].Slice(data).ToArray());
        Assert.Equal(4, nals[0].StartCodeLength);
        Assert.Equal(new byte[] { 0x68, 3 }, nals[1].Slice(data).ToArray());
        Assert.Equal(3, nals[1].StartCodeLength);
        Assert.Equal(new byte[] { 0x65, 9, 9, 9 }, nals[2].Slice(data).ToArray());
    }

    [Fact]
    public void Split_NoStartCode_Empty()
    {
        Assert.Empty(AnnexB.Split(new byte[] { 1, 2, 3, 4 }));
        Assert.Empty(AnnexB.Split(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void H264_TypesAndKeyframe()
    {
        byte[] idr = { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE, 0, 0, 0, 1, 0x65, 0x88 };
        byte[] p = { 0, 0, 0, 1, 0x41, 0x9A };
        Assert.Equal(H264NalType.Sps, AnnexB.H264Type(0x67));
        Assert.Equal(H264NalType.Pps, AnnexB.H264Type(0x68));
        Assert.Equal(H264NalType.Idr, AnnexB.H264Type(0x65));
        Assert.True(AnnexB.ContainsKeyframe(VideoCodec.H264, idr));
        Assert.True(AnnexB.ContainsParameterSets(VideoCodec.H264, idr));
        Assert.False(AnnexB.ContainsKeyframe(VideoCodec.H264, p));
        Assert.Single(AnnexB.ExtractNals(VideoCodec.H264, idr, H264NalType.Sps));
    }

    [Fact]
    public void H265_TypesAndKeyframe()
    {
        // VPS(32)=0x40, SPS(33)=0x42, PPS(34)=0x44, IDR_W_RADL(19)=0x26, TRAIL_R(1)=0x02
        byte[] key = { 0, 0, 0, 1, 0x40, 1, 0, 0, 0, 1, 0x42, 1, 0, 0, 0, 1, 0x44, 1, 0, 0, 0, 1, 0x26, 1, 0xAF };
        byte[] delta = { 0, 0, 0, 1, 0x02, 1, 0xD0 };
        Assert.Equal(H265NalType.Vps, AnnexB.H265Type(0x40));
        Assert.Equal(H265NalType.IdrWRadl, AnnexB.H265Type(0x26));
        Assert.True(AnnexB.ContainsKeyframe(VideoCodec.H265, key));
        Assert.True(AnnexB.ContainsParameterSets(VideoCodec.H265, key));
        Assert.False(AnnexB.ContainsKeyframe(VideoCodec.H265, delta));
    }

    [Fact]
    public void ToLengthPrefixed()
    {
        byte[] data = { 0, 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68 };
        Assert.Equal(new byte[] { 0, 0, 0, 2, 0x67, 1, 0, 0, 0, 1, 0x68 }, AnnexB.ToLengthPrefixed(data));
    }
}
