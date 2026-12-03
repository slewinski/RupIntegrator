using Ex2PscdInterface.Ex2PscdManageAccountOutService;
using System;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace SapPOHelper
{
    public class ChngSAPPwd
    {
        private static ManageAccountResponse CallManageAccount(string newPassword)
        {
            var request = new ManageAccountRequest { NoweHaslo = newPassword };
            var response = (ManageAccountResponse)ZSRKRequestHelper.CallSAPMethod("ManageAccountOut", request);
            if (response == null)
                throw new InvalidOperationException("Usługa ManageAccountOut nie zwróciła odpowiedzi.");

            return response;
        }

        private static DateTime? ParseExpirationDate(ManageAccountResponse response)
        {
            DateTime date;
            if (DateTime.TryParseExact(response.DataWygasnieciaHasla, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                return date;

            return null;
        }

        private static bool IsError(Komunikat message)
        {
            return message != null && (message.RodzajKomunikatu == "E" || message.RodzajKomunikatu == "A" || message.RodzajKomunikatu == "X");
        }

        private static string FormatMessage(Komunikat message)
        {
            string text = String.Join(" ", new[] { message.RodzajKomunikatu, message.IDKomunikatu, message.NumerKomunikatu, message.Komunikat1 }
                .Where(value => !String.IsNullOrWhiteSpace(value)));
            return text.Length == 0 ? "ZSRK zwrócił komunikat bez treści." : text;
        }

        private static string DisplayMessages(ManageAccountResponse response, out bool hasError)
        {
            var messages = response.Komunikaty ?? new Komunikat[0];
            var first = messages.FirstOrDefault(m => m != null);
            var error = messages.FirstOrDefault(m => m != null && m.RodzajKomunikatu == "E") ?? messages.FirstOrDefault(IsError);
            hasError = error != null;

            if (first == null)
                return String.Empty;

            string text = FormatMessage(first);
            if (error != null && error != first)
                text += Environment.NewLine + FormatMessage(error);
            return text;
        }

        public static DateTime? GetPasswordExpirationDate()
        {
            var response = CallManageAccount(null);
            if (response.Komunikaty != null)
            {
                string errors = String.Join(Environment.NewLine, response.Komunikaty.Where(IsError).Select(FormatMessage));
                if (errors.Length > 0)
                    throw new InvalidOperationException("Błąd odczytu ważności hasła MEP." + Environment.NewLine + errors);
            }

            return ParseExpirationDate(response);
        }

        public static int GetPwdExpirationTime()
        {
            DateTime? expirationDate = ParseExpirationDate(CallManageAccount(null));
            return expirationDate.HasValue ? (expirationDate.Value - DateTime.Today).Days : -1;
        }

        private static ManageAccountResponse ChangePassword(string password)
        {
            if (String.IsNullOrWhiteSpace(password))
                throw new ArgumentException("Nowe hasło nie może być puste.");

            return CallManageAccount(password);
        }

        public static Komunikat SetNewPassword(string password)
        {
            return ChangePassword(password).Komunikaty?.FirstOrDefault();
        }

        internal static bool TryChangePassword(string password, out string message)
        {
            return ConfirmPasswordChange(ChangePassword(password), out message);
        }

        internal static bool ConfirmPasswordChange(ManageAccountResponse response, out string message)
        {
            bool hasError;
            message = DisplayMessages(response, out hasError);
            if (message.Length == 0)
                message = "ZSRK nie potwierdził zmiany hasła MEP.";
            return !hasError && response.Komunikaty != null && response.Komunikaty.Any(m => m != null && m.RodzajKomunikatu == "S");
        }

        internal static bool GetExpirationPrompt(ManageAccountResponse response, DateTime today, int days, out string message)
        {
            bool hasError;
            message = DisplayMessages(response, out hasError);
            if (hasError)
                return false;

            DateTime? expiration = ParseExpirationDate(response);
            if (!expiration.HasValue)
            {
                if (message.Length > 0)
                    message += Environment.NewLine;
                message += "ZSRK nie podał prawidłowej daty wygaśnięcia hasła MEP.";
                return false;
            }

            int daysRemaining = (expiration.Value - today.Date).Days;
            if (daysRemaining > days)
                return false;

            string deadline;
            if (daysRemaining < 0)
                deadline = String.Format("Hasło MEP wygasło {0:dd.MM.yyyy}.", expiration.Value);
            else if (daysRemaining == 0)
                deadline = "Hasło MEP wygasa dzisiaj.";
            else
                deadline = String.Format("Hasło MEP wygasa {0:dd.MM.yyyy} (za {1} {2}).", expiration.Value, daysRemaining, daysRemaining == 1 ? "dzień" : "dni");
            if (message.Length > 0)
                message += Environment.NewLine + Environment.NewLine;
            message += deadline + " Czy chcesz zmienić hasło w ZSRK?";
            return true;
        }

        public static bool VerifySAPPwdExpire(int days)
        {
            return VerifySAPPwdExpire(days, null);
        }

        public static bool VerifySAPPwdExpire(int days, IWin32Window owner)
        {
            var response = CallManageAccount(null);
            string message;
            const string title = "Ważność hasła MEP";
            if (GetExpirationPrompt(response, DateTime.Today, days, out message))
                return MessageBox.Show(owner, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

            if (message.Length > 0)
            {
                bool error = response.Komunikaty != null && response.Komunikaty.Any(IsError);
                MessageBox.Show(owner, message, title, MessageBoxButtons.OK, error ? MessageBoxIcon.Error : MessageBoxIcon.Information);
            }
            return false;
        }
    }
}
