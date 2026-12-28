namespace AsarNexus.Contracts.Wire;

/// <summary>
/// Forge <c>JoinLobbyResponse</c> tree: single struct layer with f0 INT32 status and f1 INT32 nonce.
/// </summary>
public sealed class JoinLobbyResponse
{
    /// <summary>f0. 0 = accepted; 12 = client-side recovery.</summary>
    public int Status { get; set; }

    /// <summary>f1. Matches snapshot field 40 <c>lobbyActivationNonce</c>.</summary>
    public int Nonce { get; set; }
}

public static class ForgeJoinLobbyResponseCodec
{
    public static byte[] Encode(JoinLobbyResponse value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return BondCompact.EncodeStruct(
        [
            [
                BondCompact.Field(0, BondType.Int32, value.Status),
                BondCompact.Field(1, BondType.Int32, value.Nonce),
            ],
        ]);
    }

    public static byte[] Encode(int status, int nonce) =>
        Encode(new JoinLobbyResponse { Status = status, Nonce = nonce });

    public static JoinLobbyResponse Decode(byte[] data)
    {
        var layers = BondCompact.DecodeStruct(data);
        BondCompact.Require(layers.Count == 1, "wrong structure inheritance");
        var fields = GuidWire.Index(layers[0], [0, 1], "unknown wire field");
        return new JoinLobbyResponse
        {
            Status = GuidWire.Get(fields, 0, BondType.Int32, 0),
            Nonce = GuidWire.Get(fields, 1, BondType.Int32, 0),
        };
    }
}
