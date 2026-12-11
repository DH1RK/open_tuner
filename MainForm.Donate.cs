using System.Drawing;
using System.Windows.Forms;

namespace opentuner
{
    // "Donate" at the right end of the menu bar, left of "Mute all", visible all the time. The support link of the start page
    // opens the same page.
    public partial class MainForm
    {
        private const string DonateUrl = "https://paypal.me/dh1rk";

        private void BuildDonateMenu()
        {
            var donate = new ToolStripMenuItem("\u2665 Donate")
            {
                Alignment = ToolStripItemAlignment.Right,
                ForeColor = Color.FromArgb(100, 180, 255),
                ToolTipText = "Support the development: opens PayPal in the browser"
            };
            donate.Click += (s, e) => OpenDonatePage();
            menuStrip1.Items.Add(donate);   // right aligned items: added after "Mute all", so it stands left of it
        }

        private static void OpenDonatePage()
        {
            opentuner.Utilities.CommonFunctions.OpenUrl(DonateUrl);
        }
    }
}
