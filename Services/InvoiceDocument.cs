using System.Globalization;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace CharleyCompany.Dashboard.Web.Services;

internal static class InvoiceDocument
{
    internal static byte[] Render(ProposalSnapshot customer,Invoice invoice,DateOnly issued)
    {
        ProposalDocument.ConfigureFonts();
        using var pdf=new PdfDocument();
        pdf.Info.Title=$"Invoice CC-INV-{invoice.Id}";
        var page=pdf.AddPage();
        page.Width=XUnit.FromPoint(612);
        page.Height=XUnit.FromPoint(792);
        using(var g=XGraphics.FromPdfPage(page))
        {
            var regular=new XFont("CentCom",11);
            var bold=new XFont("CentCom",14,XFontStyleEx.Bold);
            var title=new XFont("CentCom",24,XFontStyleEx.Bold);
            var ink=new XSolidBrush(XColor.FromArgb(21,45,59));
            var accent=new XSolidBrush(XColor.FromArgb(0,103,103));
            double y=55;
            void Line(string value,XFont font)
            {
                var text=value.Replace('\r',' ').Replace('\n',' ').Trim();
                while(text.Length>0)
                {
                    var n=text.Length;
                    while(n>1 && g.MeasureString(text[..n],font).Width>510)n--;
                    if(n<text.Length && text.LastIndexOf(' ',n)>0)n=text.LastIndexOf(' ',n);
                    g.DrawString(text[..n],font,font==regular?ink:accent,50,y);
                    y+=font.Size+7;
                    text=text[n..].TrimStart();
                }
            }
            Line(customer.Company,bold);
            y+=22;
            Line(pdf.Info.Title,title);
            Line($"Issued {issued:MMM d, yyyy}     /     Due {invoice.Due:MMM d, yyyy}",regular);
            y+=26;
            Line("Bill to",bold);
            Line(customer.CustomerName,regular);
            Line(customer.Address,regular);
            y+=26;
            Line($"Job CC-{invoice.Work}    /    Estimate {customer.Estimate}",bold);
            Line(invoice.Description,regular);
            y+=25;
            Line("Amount due   "+invoice.Amount.ToString("C2",CultureInfo.GetCultureInfo("en-US")),title);
            y+=20;
            Line("Please reference CC-INV-"+invoice.Id+" with your payment.",regular);
            Line("Payment terms and instructions follow your signed agreement.",regular);
            if(y>770)throw new WorkforceError("Invoice text exceeds one page. Review the billing details.");
        }
        using var output=new MemoryStream();
        pdf.Save(output,false);
        return output.ToArray();
    }
}
