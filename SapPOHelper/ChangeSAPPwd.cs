using System;
using System.Windows.Forms;

namespace SapPOHelper
{
    public partial class ChangeSAPPwd : Form
    {
        public string NewPassword { get; set; }
        public string ServiceMessage { get; private set; }

        public ChangeSAPPwd()
        {
            InitializeComponent();
        }

        private void rbOK_Click(object sender, EventArgs e)
        {
            string password = tbNewPassword.Text;
            if (password != tbRepeatPwd.Text)
            {
                tbMessage.Text = "Nowe hasło różni się od powtórzenia.";
                return;
            }
            if (String.IsNullOrWhiteSpace(password))
            {
                tbMessage.Text = "Nowe hasło nie może być puste.";
                return;
            }

            try
            {
                string message;
                if (!ChngSAPPwd.TryChangePassword(password, out message))
                {
                    tbMessage.Text = message;
                    return;
                }
                NewPassword = password;
                ServiceMessage = message;
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                tbMessage.Text = "Nie udało się zmienić hasła MEP." + Environment.NewLine + ex.Message;
            }
        }
    }
}
