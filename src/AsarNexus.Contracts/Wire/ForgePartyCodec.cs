namespace AsarNexus.Contracts.Wire;

/// <summary>
/// Party roster carried as <c>maybe&lt;list&lt;list&lt;uint64&gt;&gt;&gt;</c>. Device groups
/// have no leader field; group order is never leader authority.
/// </summary>
public sealed class PartyRosterUpdateRequest
{
    /// <summary>Null means the field is absent; otherwise up to four device groups.</summary>
    public List<List<string>>? MembersGroupedByDevice { get; set; }
}

public static class ForgePartyCodec
{
    public static byte[] EncodePartyRosterUpdateRequest(PartyRosterUpdateRequest value)
    {
        Validate(value.MembersGroupedByDevice);
        var fields = new List<WireField>();
        if (value.MembersGroupedByDevice is not null)
        {
            fields.Add(BondCompact.Field(0, BondType.List, new WireList(BondType.List,
                value.MembersGroupedByDevice.Select(static group => (object?)new WireList(BondType.UInt64,
                    group.Select(static xuid => (object?)BondCompact.ParseU64(xuid)))))));
        }

        return BondCompact.EncodeStruct([fields]);
    }

    public static PartyRosterUpdateRequest DecodePartyRosterUpdateRequest(byte[] body)
    {
        var layers = BondCompact.DecodeStruct(body);
        BondCompact.Require(layers.Count == 1 && layers[0].Count <= 1, "invalid party roster structure");
        if (layers[0].Count == 0)
        {
            return new PartyRosterUpdateRequest { MembersGroupedByDevice = null };
        }

        var field = layers[0][0];
        BondCompact.Require(field.Id == 0 && field.Type == BondType.List && field.Value is WireList, "invalid party roster field");
        var outer = (WireList)field.Value!;
        BondCompact.Require(outer.ElementType == BondType.List, "invalid party roster field");
        var groups = new List<List<string>>();
        foreach (var element in outer.Values)
        {
            BondCompact.Require(element is WireList, "invalid party member type");
            var inner = (WireList)element!;
            BondCompact.Require(inner.ElementType == BondType.UInt64, "invalid party member type");
            groups.Add(inner.Values.Select(static value => BondCompact.ToU64String((ulong)value!)).ToList());
        }

        Validate(groups);
        return new PartyRosterUpdateRequest { MembersGroupedByDevice = groups };
    }

    private static void Validate(List<List<string>>? groups)
    {
        BondCompact.Require(groups is null || groups.Count <= 4, "invalid party devices");
        if (groups is null)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in groups)
        {
            BondCompact.Require(device.Count <= 4, "invalid party device members");
            foreach (var xuid in device)
            {
                BondCompact.Require(WireText.IsCanonicalU64(xuid) && !seen.Contains(xuid), "invalid party XUID");
                seen.Add(xuid);
            }
        }

        BondCompact.Require(seen.Count <= 4, "party exceeds campaign capacity");
    }
}
