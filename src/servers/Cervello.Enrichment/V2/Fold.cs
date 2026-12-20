using System.Security.Cryptography;
using System.Text;
using System.Globalization;

namespace Cervello.Enrichment.V2;

/// <summary>
/// Accent and case folding for slugs and matching (contract section 3.4).
/// The engine runs with InvariantGlobalization, where <c>string.Normalize</c> is a no-op, so NFKD is NOT
/// used: a static table (generated once from NFKD over Latin, Latin Extended, compatibility letters and
/// full-width alphanumerics) maps precomposed letters to their ASCII base, and combining marks that are
/// already separate code points are dropped by Unicode category. The result is identical to NFKD plus
/// mark removal for every letter the table covers.
/// </summary>
public static class Fold
{
    private static readonly Dictionary<char, string> Decomposition = BuildTable();

    // generated: "<char as \\uXXXX>=<ascii>;" entries (NFKD, marks removed)
    private const string Table =
        "\u00aa=a;\u00b2=2;\u00b3=3;\u00b9=1;\u00ba=o;\u00c0=A;\u00c1=A;\u00c2=A;\u00c3=A;\u00c4=A;\u00c5=A;" +
        "\u00c7=C;\u00c8=E;\u00c9=E;\u00ca=E;\u00cb=E;\u00cc=I;\u00cd=I;\u00ce=I;\u00cf=I;\u00d1=N;\u00d2=O;" +
        "\u00d3=O;\u00d4=O;\u00d5=O;\u00d6=O;\u00d9=U;\u00da=U;\u00db=U;\u00dc=U;\u00dd=Y;\u00e0=a;\u00e1=a;" +
        "\u00e2=a;\u00e3=a;\u00e4=a;\u00e5=a;\u00e7=c;\u00e8=e;\u00e9=e;\u00ea=e;\u00eb=e;\u00ec=i;\u00ed=i;" +
        "\u00ee=i;\u00ef=i;\u00f1=n;\u00f2=o;\u00f3=o;\u00f4=o;\u00f5=o;\u00f6=o;\u00f9=u;\u00fa=u;\u00fb=u;" +
        "\u00fc=u;\u00fd=y;\u00ff=y;\u0100=A;\u0101=a;\u0102=A;\u0103=a;\u0104=A;\u0105=a;\u0106=C;\u0107=c;" +
        "\u0108=C;\u0109=c;\u010a=C;\u010b=c;\u010c=C;\u010d=c;\u010e=D;\u010f=d;\u0112=E;\u0113=e;\u0114=E;" +
        "\u0115=e;\u0116=E;\u0117=e;\u0118=E;\u0119=e;\u011a=E;\u011b=e;\u011c=G;\u011d=g;\u011e=G;\u011f=g;" +
        "\u0120=G;\u0121=g;\u0122=G;\u0123=g;\u0124=H;\u0125=h;\u0128=I;\u0129=i;\u012a=I;\u012b=i;\u012c=I;" +
        "\u012d=i;\u012e=I;\u012f=i;\u0130=I;\u0132=IJ;\u0133=ij;\u0134=J;\u0135=j;\u0136=K;\u0137=k;\u0139=L;" +
        "\u013a=l;\u013b=L;\u013c=l;\u013d=L;\u013e=l;\u0143=N;\u0144=n;\u0145=N;\u0146=n;\u0147=N;\u0148=n;" +
        "\u014c=O;\u014d=o;\u014e=O;\u014f=o;\u0150=O;\u0151=o;\u0154=R;\u0155=r;\u0156=R;\u0157=r;\u0158=R;" +
        "\u0159=r;\u015a=S;\u015b=s;\u015c=S;\u015d=s;\u015e=S;\u015f=s;\u0160=S;\u0161=s;\u0162=T;\u0163=t;" +
        "\u0164=T;\u0165=t;\u0168=U;\u0169=u;\u016a=U;\u016b=u;\u016c=U;\u016d=u;\u016e=U;\u016f=u;\u0170=U;" +
        "\u0171=u;\u0172=U;\u0173=u;\u0174=W;\u0175=w;\u0176=Y;\u0177=y;\u0178=Y;\u0179=Z;\u017a=z;\u017b=Z;" +
        "\u017c=z;\u017d=Z;\u017e=z;\u017f=s;\u01a0=O;\u01a1=o;\u01af=U;\u01b0=u;\u01c4=DZ;\u01c5=Dz;\u01c6=dz;" +
        "\u01c7=LJ;\u01c8=Lj;\u01c9=lj;\u01ca=NJ;\u01cb=Nj;\u01cc=nj;\u01cd=A;\u01ce=a;\u01cf=I;\u01d0=i;" +
        "\u01d1=O;\u01d2=o;\u01d3=U;\u01d4=u;\u01d5=U;\u01d6=u;\u01d7=U;\u01d8=u;\u01d9=U;\u01da=u;\u01db=U;" +
        "\u01dc=u;\u01de=A;\u01df=a;\u01e0=A;\u01e1=a;\u01e6=G;\u01e7=g;\u01e8=K;\u01e9=k;\u01ea=O;\u01eb=o;" +
        "\u01ec=O;\u01ed=o;\u01f0=j;\u01f1=DZ;\u01f2=Dz;\u01f3=dz;\u01f4=G;\u01f5=g;\u01f8=N;\u01f9=n;\u01fa=A;" +
        "\u01fb=a;\u0200=A;\u0201=a;\u0202=A;\u0203=a;\u0204=E;\u0205=e;\u0206=E;\u0207=e;\u0208=I;\u0209=i;" +
        "\u020a=I;\u020b=i;\u020c=O;\u020d=o;\u020e=O;\u020f=o;\u0210=R;\u0211=r;\u0212=R;\u0213=r;\u0214=U;" +
        "\u0215=u;\u0216=U;\u0217=u;\u0218=S;\u0219=s;\u021a=T;\u021b=t;\u021e=H;\u021f=h;\u0226=A;\u0227=a;" +
        "\u0228=E;\u0229=e;\u022a=O;\u022b=o;\u022c=O;\u022d=o;\u022e=O;\u022f=o;\u0230=O;\u0231=o;\u0232=Y;" +
        "\u0233=y;\u1e00=A;\u1e01=a;\u1e02=B;\u1e03=b;\u1e04=B;\u1e05=b;\u1e06=B;\u1e07=b;\u1e08=C;\u1e09=c;" +
        "\u1e0a=D;\u1e0b=d;\u1e0c=D;\u1e0d=d;\u1e0e=D;\u1e0f=d;\u1e10=D;\u1e11=d;\u1e12=D;\u1e13=d;\u1e14=E;" +
        "\u1e15=e;\u1e16=E;\u1e17=e;\u1e18=E;\u1e19=e;\u1e1a=E;\u1e1b=e;\u1e1c=E;\u1e1d=e;\u1e1e=F;\u1e1f=f;" +
        "\u1e20=G;\u1e21=g;\u1e22=H;\u1e23=h;\u1e24=H;\u1e25=h;\u1e26=H;\u1e27=h;\u1e28=H;\u1e29=h;\u1e2a=H;" +
        "\u1e2b=h;\u1e2c=I;\u1e2d=i;\u1e2e=I;\u1e2f=i;\u1e30=K;\u1e31=k;\u1e32=K;\u1e33=k;\u1e34=K;\u1e35=k;" +
        "\u1e36=L;\u1e37=l;\u1e38=L;\u1e39=l;\u1e3a=L;\u1e3b=l;\u1e3c=L;\u1e3d=l;\u1e3e=M;\u1e3f=m;\u1e40=M;" +
        "\u1e41=m;\u1e42=M;\u1e43=m;\u1e44=N;\u1e45=n;\u1e46=N;\u1e47=n;\u1e48=N;\u1e49=n;\u1e4a=N;\u1e4b=n;" +
        "\u1e4c=O;\u1e4d=o;\u1e4e=O;\u1e4f=o;\u1e50=O;\u1e51=o;\u1e52=O;\u1e53=o;\u1e54=P;\u1e55=p;\u1e56=P;" +
        "\u1e57=p;\u1e58=R;\u1e59=r;\u1e5a=R;\u1e5b=r;\u1e5c=R;\u1e5d=r;\u1e5e=R;\u1e5f=r;\u1e60=S;\u1e61=s;" +
        "\u1e62=S;\u1e63=s;\u1e64=S;\u1e65=s;\u1e66=S;\u1e67=s;\u1e68=S;\u1e69=s;\u1e6a=T;\u1e6b=t;\u1e6c=T;" +
        "\u1e6d=t;\u1e6e=T;\u1e6f=t;\u1e70=T;\u1e71=t;\u1e72=U;\u1e73=u;\u1e74=U;\u1e75=u;\u1e76=U;\u1e77=u;" +
        "\u1e78=U;\u1e79=u;\u1e7a=U;\u1e7b=u;\u1e7c=V;\u1e7d=v;\u1e7e=V;\u1e7f=v;\u1e80=W;\u1e81=w;\u1e82=W;" +
        "\u1e83=w;\u1e84=W;\u1e85=w;\u1e86=W;\u1e87=w;\u1e88=W;\u1e89=w;\u1e8a=X;\u1e8b=x;\u1e8c=X;\u1e8d=x;" +
        "\u1e8e=Y;\u1e8f=y;\u1e90=Z;\u1e91=z;\u1e92=Z;\u1e93=z;\u1e94=Z;\u1e95=z;\u1e96=h;\u1e97=t;\u1e98=w;" +
        "\u1e99=y;\u1e9b=s;\u1ea0=A;\u1ea1=a;\u1ea2=A;\u1ea3=a;\u1ea4=A;\u1ea5=a;\u1ea6=A;\u1ea7=a;\u1ea8=A;" +
        "\u1ea9=a;\u1eaa=A;\u1eab=a;\u1eac=A;\u1ead=a;\u1eae=A;\u1eaf=a;\u1eb0=A;\u1eb1=a;\u1eb2=A;\u1eb3=a;" +
        "\u1eb4=A;\u1eb5=a;\u1eb6=A;\u1eb7=a;\u1eb8=E;\u1eb9=e;\u1eba=E;\u1ebb=e;\u1ebc=E;\u1ebd=e;\u1ebe=E;" +
        "\u1ebf=e;\u1ec0=E;\u1ec1=e;\u1ec2=E;\u1ec3=e;\u1ec4=E;\u1ec5=e;\u1ec6=E;\u1ec7=e;\u1ec8=I;\u1ec9=i;" +
        "\u1eca=I;\u1ecb=i;\u1ecc=O;\u1ecd=o;\u1ece=O;\u1ecf=o;\u1ed0=O;\u1ed1=o;\u1ed2=O;\u1ed3=o;\u1ed4=O;" +
        "\u1ed5=o;\u1ed6=O;\u1ed7=o;\u1ed8=O;\u1ed9=o;\u1eda=O;\u1edb=o;\u1edc=O;\u1edd=o;\u1ede=O;\u1edf=o;" +
        "\u1ee0=O;\u1ee1=o;\u1ee2=O;\u1ee3=o;\u1ee4=U;\u1ee5=u;\u1ee6=U;\u1ee7=u;\u1ee8=U;\u1ee9=u;\u1eea=U;" +
        "\u1eeb=u;\u1eec=U;\u1eed=u;\u1eee=U;\u1eef=u;\u1ef0=U;\u1ef1=u;\u1ef2=Y;\u1ef3=y;\u1ef4=Y;\u1ef5=y;" +
        "\u1ef6=Y;\u1ef7=y;\u1ef8=Y;\u1ef9=y;\u2160=I;\u2161=II;\u2162=III;\u2163=IV;\u2164=V;\u2165=VI;" +
        "\u2166=VII;\u2167=VIII;\u2168=IX;\u2169=X;\u216a=XI;\u216b=XII;\u216c=L;\u216d=C;\u216e=D;\u216f=M;" +
        "\u2170=i;\u2171=ii;\u2172=iii;\u2173=iv;\u2174=v;\u2175=vi;\u2176=vii;\u2177=viii;\u2178=ix;\u2179=x;" +
        "\u217a=xi;\u217b=xii;\u217c=l;\u217d=c;\u217e=d;\u217f=m;\ufb00=ff;\ufb01=fi;\ufb02=fl;\ufb03=ffi;" +
        "\ufb04=ffl;\ufb05=st;\ufb06=st;\uff10=0;\uff11=1;\uff12=2;\uff13=3;\uff14=4;\uff15=5;\uff16=6;\uff17=7;" +
        "\uff18=8;\uff19=9;\uff21=A;\uff22=B;\uff23=C;\uff24=D;\uff25=E;\uff26=F;\uff27=G;\uff28=H;\uff29=I;" +
        "\uff2a=J;\uff2b=K;\uff2c=L;\uff2d=M;\uff2e=N;\uff2f=O;\uff30=P;\uff31=Q;\uff32=R;\uff33=S;\uff34=T;" +
        "\uff35=U;\uff36=V;\uff37=W;\uff38=X;\uff39=Y;\uff3a=Z;\uff41=a;\uff42=b;\uff43=c;\uff44=d;\uff45=e;" +
        "\uff46=f;\uff47=g;\uff48=h;\uff49=i;\uff4a=j;\uff4b=k;\uff4c=l;\uff4d=m;\uff4e=n;\uff4f=o;\uff50=p;" +
        "\uff51=q;\uff52=r;\uff53=s;\uff54=t;\uff55=u;\uff56=v;\uff57=w;\uff58=x;\uff59=y;\uff5a=z;\u2070=0;" +
        "\u2071=i;\u2074=4;\u2075=5;\u2076=6;\u2077=7;\u2078=8;\u2079=9;\u207f=n;\u2080=0;\u2081=1;\u2082=2;" +
        "\u2083=3;\u2084=4;\u2085=5;\u2086=6;\u2087=7;\u2088=8;\u2089=9;\u2090=a;\u2091=e;\u2092=o;\u2093=x;" +
        "\u2095=h;\u2096=k;\u2097=l;\u2098=m;\u2099=n;\u209a=p;\u209b=s;\u209c=t;";

    private static Dictionary<char, string> BuildTable()
    {
        var d = new Dictionary<char, string>();
        foreach (var entry in Table.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = entry.IndexOf('=');
            d[entry[0]] = entry[(eq + 1)..];
        }
        return d;
    }

    /// <summary>Contract 3.4 <c>fold(s)</c>: ASCII slug text, <c>-</c> separated.</summary>
    public static string Slug(string s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (ch < 0x80) { sb.Append(ch); continue; }
            if (Decomposition.TryGetValue(ch, out var rep)) { sb.Append(rep); continue; }
            switch (ch)
            {
                case '\u00df': sb.Append("ss"); break;
                case '\u00e6': case '\u00c6': sb.Append("ae"); break;
                case '\u0153': case '\u0152': sb.Append("oe"); break;
                case '\u00f8': case '\u00d8': sb.Append('o'); break;
                case '\u0111': case '\u0110': sb.Append('d'); break;
                case '\u0142': case '\u0141': sb.Append('l'); break;
                case '\u00fe': sb.Append("th"); break;
                case '\u00f0': sb.Append('d'); break;
                default: sb.Append(ch); break;
            }
        }
        var lowered = sb.ToString().ToLowerInvariant();
        var outp = new StringBuilder(lowered.Length);
        var pendingDash = false;
        foreach (var ch in lowered)
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');
            if (ok)
            {
                if (pendingDash && outp.Length > 0) outp.Append('-');
                pendingDash = false;
                outp.Append(ch);
            }
            else pendingDash = true;
        }
        if (outp.Length == 0)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(s));
            return "x" + Convert.ToHexString(hash).ToLowerInvariant()[..8];
        }
        return outp.ToString();
    }

    /// <summary><c>mfold</c>: the folded form with every <c>-</c> read as a word separator (words joined by one space).</summary>
    public static string Match(string s) => Slug(s).Replace('-', ' ');

    /// <summary>The words of <see cref="Match"/>.</summary>
    public static string[] Words(string s) => Match(s).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
