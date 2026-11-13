using System.Collections.Generic;

namespace Br4Decoder
{
    /// <summary>
    /// Port of CAttributeDecoderV4::LoadDeclarations (func9306) - see
    /// BR4-FORMAT-SPEC.md section 5.1. Only the schema (name-hash + type) is
    /// implemented; per-feature attribute VALUE decoding (ReadAttributes, func9325)
    /// is not wired in yet - not needed for bare geometry.
    /// </summary>
    public static class AttributeDecoder
    {
        public static List<AttributeDeclaration> LoadDeclarations(BitStream bs)
        {
            var list = new List<AttributeDeclaration>();
            ulong count = bs.ReadVarUInt();
            for (ulong i = 0; i < count; i++)
            {
                uint nameHash = bs.GetBits(32);
                int typeSelector = (int)bs.GetBits(8);
                list.Add(new AttributeDeclaration { NameHash = nameHash, TypeSelector = typeSelector });
            }
            return list;
        }
    }
}
