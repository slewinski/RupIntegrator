using Cons2RupModel;
using ConsImport;
using ConsInterfeces.Rup2ConsGetStatusContentSystemData;
using RupDatabase;
using System;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Serialization;

namespace Rup2ConsService
{
    internal sealed class ConsSapStatusWorker
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(typeof(ConsSapStatusWorker));
        private static readonly XmlSerializer responseSerializer = new XmlSerializer(typeof(GetStatusContentSystemDataResponse));
        private const int LeaseMinutes = 15;

        private readonly ConsSapStatusClassifier _classifier;
        private readonly int _pollIntervalMinutes;
        private readonly int _idleDelayMilliseconds;

        public ConsSapStatusWorker(ConsSapStatusClassifier classifier, int pollIntervalMinutes, int idleDelayMilliseconds)
        {
            if (classifier == null)
                throw new ArgumentNullException("classifier");
            if (pollIntervalMinutes < 1)
                throw new ArgumentOutOfRangeException("pollIntervalMinutes");
            if (idleDelayMilliseconds < 1)
                throw new ArgumentOutOfRangeException("idleDelayMilliseconds");

            _classifier = classifier;
            _pollIntervalMinutes = pollIntervalMinutes;
            _idleDelayMilliseconds = idleDelayMilliseconds;
        }

        public void Run(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    Guid pollToken = Guid.NewGuid();
                    var transfer = TryClaimTransfer(pollToken);
                    if (transfer != null)
                    {
                        CheckStatus(transfer, pollToken);
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                        return;
                    log.Error("Błąd obsługi kolejki statusów poczekalni SAP.", ex);
                }

                if (token.IsCancellationRequested || token.WaitHandle.WaitOne(_idleDelayMilliseconds))
                    return;
            }
        }

        private sealed class ClaimedTransfer
        {
            public int Id { get; set; }
            public Guid? ImportGuid { get; set; }
            public bool HasRetrySource { get; set; }
        }

        private static ClaimedTransfer TryClaimTransfer(Guid pollToken)
        {
            const string sql = @"
                DECLARE @claimed TABLE (Id int, ImportGuid uniqueidentifier, HasRetrySource bit);
                ;WITH due AS
                (
                    SELECT TOP (1) Id, guidImport, sapStatusNextCheckUtc, sapStatusPollToken,
                           consJobItemId, idSprawyWydzial, idStronyWydzial
                    FROM dbo.ConsKartaTransfer WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                    WHERE status = @Done AND sapStatus = @Awaiting
                      AND (sapStatusNextCheckUtc IS NULL OR sapStatusNextCheckUtc <= SYSUTCDATETIME())
                    ORDER BY sapStatusNextCheckUtc, Id
                )
                UPDATE due
                SET sapStatusPollToken = @Token, sapStatusNextCheckUtc = DATEADD(minute, @LeaseMinutes, SYSUTCDATETIME())
                OUTPUT inserted.Id, inserted.guidImport,
                       CASE WHEN inserted.consJobItemId IS NOT NULL
                             AND inserted.idSprawyWydzial IS NOT NULL AND inserted.idStronyWydzial IS NOT NULL
                            THEN 1 ELSE 0 END INTO @claimed;
                SELECT Id, ImportGuid, HasRetrySource FROM @claimed;";

            using (var context = new RupDBEntities())
            {
                return context.Database.SqlQuery<ClaimedTransfer>(sql,
                    new SqlParameter("@Done", (int)ConsImportStatus.Done),
                    new SqlParameter("@Awaiting", SqlDbType.TinyInt) { Value = (byte)ConsSapStatus.Awaiting },
                    new SqlParameter("@Token", pollToken),
                    new SqlParameter("@LeaseMinutes", LeaseMinutes)).SingleOrDefault();
            }
        }

        private void CheckStatus(ClaimedTransfer transfer, Guid pollToken)
        {
            string responseXml = null;
            string error = null;
            ConsSapStatus status = ConsSapStatus.Awaiting;
            try
            {
                string importGuid = transfer.ImportGuid.HasValue
                    ? transfer.ImportGuid.Value.ToString("D")
                    : ReadLegacyImportGuid(transfer.Id);
                var response = ConsWebServiceHelper.GetDataStatus(importGuid);
                if (response == null)
                    throw new InvalidOperationException("SAP nie zwrócił odpowiedzi na zapytanie o status karty.");

                using (var writer = new StringWriter())
                {
                    responseSerializer.Serialize(writer, response);
                    responseXml = writer.ToString();
                }
                status = _classifier.Classify(response, out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                log.Warn("Nie udało się sprawdzić statusu SAP dla ConsKartaTransfer.Id=" + transfer.Id + ".", ex);
            }

            if (!SaveResult(transfer.Id, pollToken, status, responseXml, error))
                log.Warn("Pominięto wynik po utracie rezerwacji sprawdzenia statusu dla ConsKartaTransfer.Id=" + transfer.Id + ".");
            else if (status == ConsSapStatus.Rejected && !transfer.HasRetrySource)
                log.Warn("SAP odrzucił ConsKartaTransfer.Id=" + transfer.Id
                    + ". Do ponownego importu brakuje powiązania z zadaniem źródłowym lub identyfikatorów sprawy i strony.");
        }

        private static string ReadLegacyImportGuid(int transferId)
        {
            // Starsze transfery mają identyfikator karty tylko w treści żądania importu.
            using (var context = new RupDBEntities())
            using (var command = context.Database.Connection.CreateCommand())
            {
                command.CommandText = "SELECT payload FROM dbo.ConsKartaTransfer WHERE Id = @Id";
                command.Parameters.Add(new SqlParameter("@Id", transferId));
                command.Connection.Open();
                using (var reader = command.ExecuteReader(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow))
                {
                    if (reader.Read() && !reader.IsDBNull(0))
                    {
                        using (var payload = reader.GetTextReader(0))
                            return ReadRequestGuid(payload);
                    }
                }
            }

            throw new InvalidDataException("W zapisanym transferze brakuje GUID karty wysłanej do SAP.");
        }

        private static string ReadRequestGuid(TextReader payload)
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using (var xml = XmlReader.Create(payload, settings))
            {
                if (xml.MoveToContent() == XmlNodeType.Element
                    && xml.LocalName == "ImportContentSystemDataRequest" && !xml.IsEmptyElement)
                {
                    xml.ReadStartElement();
                    while (xml.MoveToContent() == XmlNodeType.Element)
                    {
                        if (xml.LocalName == "GUID")
                            return xml.ReadElementContentAsString().Trim();

                        xml.Skip();
                    }
                }
            }
            throw new InvalidDataException("W zapisanym XML żądania importu brakuje GUID karty wysłanej do SAP.");
        }

        private bool SaveResult(int transferId, Guid pollToken, ConsSapStatus status, string responseXml, string error)
        {
            const string sql = @"
                UPDATE dbo.ConsKartaTransfer
                SET sapStatus = @Status,
                    sapStatusCheckedAtUtc = SYSUTCDATETIME(),
                    sapStatusNextCheckUtc = CASE WHEN @Status = @Awaiting THEN DATEADD(minute, @Interval, SYSUTCDATETIME()) END,
                    sapStatusPollToken = NULL,
                    sapStatusResponse = COALESCE(@Response, sapStatusResponse),
                    sapStatusError = @Error
                WHERE Id = @Id AND status = @Done AND sapStatus = @Awaiting AND sapStatusPollToken = @Token;
                SELECT @@ROWCOUNT;";

            if (error != null && error.Length > 2000)
                error = error.Substring(0, 2000);
            using (var context = new RupDBEntities())
            {
                return context.Database.SqlQuery<int>(sql,
                    new SqlParameter("@Status", (byte)status),
                    new SqlParameter("@Awaiting", SqlDbType.TinyInt) { Value = (byte)ConsSapStatus.Awaiting },
                    new SqlParameter("@Done", (int)ConsImportStatus.Done),
                    new SqlParameter("@Interval", _pollIntervalMinutes),
                    new SqlParameter("@Response", SqlDbType.NVarChar, -1) { Value = (object)responseXml ?? DBNull.Value },
                    new SqlParameter("@Error", SqlDbType.NVarChar, 2000) { Value = (object)error ?? DBNull.Value },
                    new SqlParameter("@Id", transferId),
                    new SqlParameter("@Token", pollToken)).Single() == 1;
            }
        }
    }
}
