namespace KnsMigrator
{
    public partial class KnsKsiegi
    {
        internal string DocumentListQueryAccountType
        {
            // W starszych wpisach słownika księga KNS może mieć puste czyFPP.
            get { return czyFPP.GetValueOrDefault() == 0 ? "KN" : "F1"; }
        }
    }
}
