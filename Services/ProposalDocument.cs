using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record ProposalLine(string Description, decimal Amount);
internal sealed record ProposalSnapshot(string Company,string CustomerName,string Address,string Estimate,int Revision,
    string Scope,string Terms,List<ProposalLine> Items,decimal Subtotal,decimal Discount,decimal TaxRate,decimal Tax,decimal Total);
internal sealed record Acceptance(string FullName,string Consent,string Intent,string Method,string RequestId,
    DateTimeOffset AcceptedUtc,string OriginalSha256);

internal sealed class ProposalRow
{
    public Guid Id {get;set;}
    public long? JobId {get;set;}
    public int? ChangeNo {get;set;}
    public Guid? ContractId {get;set;}
    public Guid? PreviousId {get;set;}
    public decimal? PriorTotal {get;set;}
    public decimal? Adjustment {get;set;}
    internal string Label => JobId==null ? "proposal" : $"change order CC-{JobId} / CO-{ChangeNo}";
    internal string ConsentText => ProposalDocument.Consent.Replace("this proposal","this "+Label);
    internal string IntentText => JobId==null ? ProposalDocument.Intent :
        $"I accept {Label}, its scope, terms and revised contract value of USD {Details().Total.ToString("N2",CultureInfo.GetCultureInfo("en-US"))}. I am authorized to sign and intend my typed name to be my electronic signature.";
    public int Operation {get;set;}
    public long Customer {get;set;}
    public int Quote {get;set;}
    public int Version {get;set;}
    public string PreparedBy {get;set;}="";
    public DateTimeOffset PreparedAt {get;set;}
    public string Snapshot {get;set;}="";
    public string Recipient {get;set;}="";
    public string State {get;set;}="";
    public Guid Original {get;set;}
    public Guid Executed {get;set;}
    public Guid Evidence {get;set;}
    public DateTimeOffset Expires {get;set;}
    public string? SentBy {get;set;}
    public DateTimeOffset? SentAt {get;set;}
    public string? ProviderId {get;set;}
    public DateTimeOffset? OpenedAt {get;set;}
    public DateTimeOffset? AcceptedAt {get;set;}
    public string? Signature {get;set;}
    public DateTimeOffset? RevokedAt {get;set;}
    public string? RevokedBy {get;set;}
    public ProposalSnapshot Details()=>JsonSerializer.Deserialize<ProposalSnapshot>(Snapshot)!;
}

internal sealed class ProposalFonts : IFontResolver
{
    public FontResolverInfo ResolveTypeface(string familyName,bool isBold,bool isItalic)=>new(isBold?"bold":"regular");
    public byte[] GetFont(string faceName)
    {
        var bold=faceName=="bold";
        return File.ReadAllBytes(OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts),bold?"arialbd.ttf":"arial.ttf")
            : "/usr/share/fonts/truetype/dejavu/"+(bold?"DejaVuSans-Bold.ttf":"DejaVuSans.ttf"));
    }
}

internal static class ProposalDocument
{
    internal const string Consent="I consent to electronic records and electronic signing for this proposal. I can download and keep a copy. I may request a paper copy or decline to sign electronically by contacting the sender before signing.";
    internal const string Intent="I have read and agree to the complete proposal, including the scope, price and terms. I am authorized to sign and intend my typed name to be my electronic signature.";
    internal static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
    private static readonly CultureInfo Us=CultureInfo.GetCultureInfo("en-US");
    static ProposalDocument() => ConfigureFonts();
    internal static void ConfigureFonts() => GlobalFontSettings.FontResolver ??= new ProposalFonts();

    internal static byte[] Render(ProposalRow row,byte[]? original=null)
    {
        var data=row.Details();
        using var pdf=new PdfDocument();
        using var source=original==null ? null : new MemoryStream(original,false);
        using var imported=source==null ? null : PdfReader.Open(source,PdfDocumentOpenMode.Import);
        if(imported!=null)
            foreach(PdfPage page in imported.Pages) pdf.AddPage(page);
        pdf.Info.Title="CentCom | "+(original==null?"Official ":"Signed ")+row.Label;
        var regular=new XFont("CentCom",10);
        var bold=new XFont("CentCom",11,XFontStyleEx.Bold);
        var title=new XFont("CentCom",20,XFontStyleEx.Bold);
        var small=new XFont("CentCom",8);
        var navy=new XSolidBrush(XColor.FromArgb(21,45,59));
        var teal=new XSolidBrush(XColor.FromArgb(0,103,103));
        XGraphics? canvas=null;
        double y=0;
        void Page()
        {
            canvas?.Dispose();
            var page=pdf.AddPage();
            page.Width=XUnit.FromPoint(612);
            page.Height=XUnit.FromPoint(792);
            canvas=XGraphics.FromPdfPage(page);
            canvas.DrawRectangle(navy,0,0,612,74);
            canvas.DrawString("CENTCOM",title,XBrushes.White,44,46);
            canvas.DrawString(original==null?(row.JobId==null?"OFFICIAL PROPOSAL":"CHANGE ORDER"):"ELECTRONIC ACCEPTANCE",bold,XBrushes.White,355,44);
            canvas.DrawString($"CentCom    /    {row.Id:D}    /    Estimate version {data.Revision}    /    Page {pdf.PageCount}",small,navy,44,762);
            y=106;
        }
        void Line(string text,bool heading=false)
        {
            var font=heading?bold:regular;
            if(heading) y+=9;
            foreach(var paragraph in text.Replace("\r","").Replace('\t',' ').Split('\n'))
            {
                var remaining=paragraph.Trim();
                do
                {
                    if(y>727) Page();
                    int n=Math.Min(remaining.Length,120);
                    while(n>1 && canvas!.MeasureString(remaining[..n],font).Width>520) n--;
                    if(n<remaining.Length && remaining[..n].LastIndexOf(' ') is int space && space>0) n=space;
                    if(n>0 && char.IsHighSurrogate(remaining[n-1])) n--;
                    if(n>0)canvas!.DrawString(remaining[..n],font,heading?teal:navy,44,y);
                    y+=16;
                    remaining=remaining[n..].TrimStart();
                }while(remaining.Length>0);
            }
        }
        Page();
        Line(data.Company,true);
        Line($"Estimate {data.Estimate}   /   Version {data.Revision}   /   {row.PreparedAt:yyyy-MM-dd} UTC");
        Line("Prepared for "+data.CustomerName,true);
        Line(data.Address);
        if(row.JobId!=null)
        {
            Line($"Job CC-{row.JobId}   /   Change order CO-{row.ChangeNo}",true);
            Line($"Original contract {row.ContractId:D}");
            if(row.PreviousId!=row.ContractId)Line($"Previous signed amendment {row.PreviousId:D}");
        }
        if(original==null)
        {
            Line(row.JobId==null?"Scope of work":"Changes to the scope of work",true);
            Line(data.Scope);
            Line(row.JobId==null?"Included work and pricing (USD)":"Adjustments including applicable tax (USD)",true);
            foreach(var item in data.Items)
                Line($"{item.Amount.ToString("C2",Us)}    {item.Description}");
            if(y>615)Page();
            if(row.JobId!=null)
            {
                Line($"Previous contract value    {row.PriorTotal!.Value.ToString("C2",Us)}");
                Line($"Net adjustment    {row.Adjustment!.Value.ToString("C2",Us)}");
                Line($"Revised contract value    {data.Total.ToString("C2",Us)} USD",true);
            }
            else
            {
                Line($"Subtotal   {data.Subtotal.ToString("C2",Us)}");
                Line($"Discount   {data.Discount.ToString("C2",Us)}");
                Line($"Tax ({data.TaxRate:0.####}%)   {data.Tax.ToString("C2",Us)}");
                Line($"Total    {data.Total.ToString("C2",Us)} USD",true);
            }
            Line("Terms and payment arrangements",true);
            Line(data.Terms);
            Line($"Offer expires {row.Expires:yyyy-MM-dd HH:mm} UTC.",true);
        }
        else
        {
            var signature=JsonSerializer.Deserialize<Acceptance>(row.Signature!)!;
            Line("Total accepted    "+data.Total.ToString("C2",Us)+" USD",true);
            Line(signature.Consent);
            Line(signature.Intent);
            Line("Electronically signed by",true);
            Line(signature.FullName);
            Line($"Invitation sent to {row.Recipient}");
            Line($"Accepted {signature.AcceptedUtc:yyyy-MM-dd HH:mm:ss} UTC");
            Line(signature.Method);
            Line("Original proposal SHA-256",true);
            Line(signature.OriginalSha256);
            Line("Evidence reference "+row.Evidence.ToString("D"));
        }
        canvas!.Dispose();
        using var output=new MemoryStream();
        pdf.Save(output,false);
        return output.ToArray();
    }
}
