using Cons2RupModel;
using ConsInterfeces.Rup2ConsGetStatusContentSystemData;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Xml;

namespace Rup2ConsService
{
    public sealed class ConsSapStatusClassifier : IConfigurationSectionHandler
    {
        private readonly List<Rule> _rules = new List<Rule>();

        public bool HasRules { get { return _rules.Count > 0; } }

        public object Create(object parent, object configContext, XmlNode section)
        {
            var classifier = new ConsSapStatusClassifier();
            foreach (XmlElement element in section.ChildNodes.OfType<XmlElement>())
            {
                string state = element.GetAttribute("state");
                string messageClass = element.GetAttribute("class").Trim();
                string number = element.GetAttribute("number").Trim();
                string field = element.GetAttribute("field");
                string value = element.GetAttribute("value").Trim();
                if (element.Name != "message" || !Enum.IsDefined(typeof(ConsSapStatus), state)
                    || messageClass.Length == 0 || number.Length == 0
                    || (field.Length == 0) != (value.Length == 0))
                    throw new ConfigurationErrorsException("Niepoprawna reguła w sekcji consSapStatus.", element);

                classifier._rules.Add(new Rule
                {
                    Status = (ConsSapStatus)Enum.Parse(typeof(ConsSapStatus), state),
                    MessageClass = messageClass,
                    Number = number,
                    ReadField = GetFieldReader(field, element),
                    Value = value
                });
            }
            return classifier;
        }

        private static Func<PozycjaKomunikat, string> GetFieldReader(string field, XmlElement element)
        {
            switch (field)
            {
                case "": return null;
                case "TytulKomunikatu": return m => m.TytulKomunikatu;
                case "TrescKomunikatu": return m => m.TrescKomunikatu;
                case "Parametr1": return m => m.Parametr1;
                case "Parametr2": return m => m.Parametr2;
                case "Parametr3": return m => m.Parametr3;
                case "Parametr4": return m => m.Parametr4;
                default: throw new ConfigurationErrorsException("Nieznane pole komunikatu GetStatus: " + field, element);
            }
        }

        public ConsSapStatus Classify(GetStatusContentSystemDataResponse response, out string error)
        {
            error = null;
            if (response == null || response.ListaKomunikat == null || response.ListaKomunikat.Length == 0)
            {
                error = "GetStatus nie zwrócił komunikatów.";
                return ConsSapStatus.Awaiting;
            }

            ConsSapStatus? status = null;
            foreach (var message in response.ListaKomunikat)
            {
                if (message == null)
                {
                    error = "Pusta pozycja na liście komunikatów GetStatus.";
                    return ConsSapStatus.Awaiting;
                }

                bool matched = false;
                foreach (Rule rule in _rules.Where(r => r.Matches(message)))
                {
                    if (status.HasValue && status.Value != rule.Status)
                    {
                        error = "Sprzeczne statusy karty w odpowiedzi GetStatus.";
                        return ConsSapStatus.Awaiting;
                    }
                    matched = true;
                    status = rule.Status;
                }

                string type = (message.TypKomunikatu ?? String.Empty).Trim().ToUpperInvariant();
                if (!matched && (type == "E" || type == "A" || type == "X"))
                {
                    error = "Błąd GetStatus " + message.NumerKlasyKomunikatu + "/" + message.NumerKomunikatu
                        + ": " + message.TrescKomunikatu;
                    return ConsSapStatus.Awaiting;
                }
            }

            if (!status.HasValue)
                error = "Brak reguły dla statusu karty w odpowiedzi GetStatus.";

            return status ?? ConsSapStatus.Awaiting;
        }

        private sealed class Rule
        {
            public ConsSapStatus Status;
            public string MessageClass;
            public string Number;
            public Func<PozycjaKomunikat, string> ReadField;
            public string Value;

            public bool Matches(PozycjaKomunikat message)
            {
                return String.Equals(MessageClass, (message.NumerKlasyKomunikatu ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
                    && String.Equals(Number, (message.NumerKomunikatu ?? "").Trim(), StringComparison.Ordinal)
                    && (ReadField == null || String.Equals(Value, (ReadField(message) ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}
