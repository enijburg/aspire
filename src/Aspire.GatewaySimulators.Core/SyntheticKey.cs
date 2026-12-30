using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;

namespace Aspire.GatewaySimulators;

/// <summary>Reads a synthetic identity from a certificate subject attribute.</summary>
public static class SyntheticKey
{
    /// <summary>The X.500 subject serialNumber attribute OID (not the certificate serial number).</summary>
    public const string SubjectAttributeOid = "2.5.4.5";

    /// <summary>Checks the syntax of a synthetic test key without normalizing its value.</summary>
    public static bool IsValid(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>Reads exactly one supported subject attribute value, returning null on malformed or ambiguous input.</summary>
    public static string? Read(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        try
        {
            var reader = new AsnReader(certificate.SubjectName.RawData, AsnEncodingRules.DER);
            var sequence = reader.ReadSequence();
            string? key = null;
            while (sequence.HasData)
            {
                var set = sequence.ReadSetOf();
                while (set.HasData)
                {
                    var attribute = set.ReadSequence();
                    var oid = attribute.ReadObjectIdentifier();
                    if (oid == SubjectAttributeOid)
                    {
                        if (key is not null)
                        {
                            return null;
                        }

                        var tag = attribute.PeekTag();
                        var kind = (UniversalTagNumber)tag.TagValue;
                        if (tag.TagClass != TagClass.Universal ||
                            kind is not (UniversalTagNumber.UTF8String or UniversalTagNumber.PrintableString
                                or UniversalTagNumber.IA5String or UniversalTagNumber.BMPString))
                        {
                            return null;
                        }
                        key = attribute.ReadCharacterString(kind);
                    }
                    else
                    {
                        attribute.ReadEncodedValue();
                    }
                    attribute.ThrowIfNotEmpty();
                }
            }

            reader.ThrowIfNotEmpty();
            return IsValid(key) ? key : null;
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    /// <summary>Checks a header name using the HTTP field-name token grammar.</summary>
    public static bool IsHeaderName(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));
}
