using Cons2RupModel;
using RupDatabase;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;

namespace ConsImporterService
{
    public partial class ImportConsRequests
    {
        // Odrzucony transfer pozostaje wysłany (Done). Ponowienie ma własny GUID i status Prepared.
        private const string RejectedTransferQuery = @"
            FROM dbo.ConsKartaTransfer AS t
            JOIN dbo.ConsJobItem AS job ON job.Id = t.consJobItemId
            JOIN dbo.ConsExternalDBConnectionConfig AS cfg ON cfg.id = job.consExternalDBConnectionConfig_Id
            WHERE t.status = @p0 AND t.sapStatus = @p1 AND cfg.isActive = 1
              AND job.startDate IS NOT NULL
              AND t.idSprawyWydzial IS NOT NULL AND t.idStronyWydzial IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM dbo.ConsKartaTransfer AS child WHERE child.retryOfTransferId = t.Id)
              AND NOT EXISTS (
                  SELECT 1 FROM dbo.ConsKartaTransfer AS newer
                  JOIN dbo.ConsJobItem AS newerJob ON newerJob.Id = newer.consJobItemId
                  WHERE newer.idSprawyWydzial = t.idSprawyWydzial AND newer.idStronyWydzial = t.idStronyWydzial
                    AND newer.Id > t.Id AND newer.status IN (@p0, @p2, @p3)
                    AND newerJob.consExternalDBConnectionConfig_Id = cfg.id)";

        private int PrepareRejectedTransfers(IList<ConsExternalDBConnectionConfig> connections, DateTime cycleStart)
        {
            List<RejectedTransfer> rejected;
            try
            {
                using (var context = new RupDBEntities())
                {
                    rejected = context.Database.SqlQuery<RejectedTransfer>(@"
                        SELECT t.Id AS TransferId, job.Id AS JobId, cfg.id AS ConnectionId,
                               t.idSprawyWydzial AS CaseId, t.idStronyWydzial AS PartyId,
                               job.startDate AS RangeStart " + RejectedTransferQuery +
                        " AND (t.sapStatusCheckedAtUtc IS NULL OR t.sapStatusCheckedAtUtc <= @p4)",
                        (int)ConsImportStatus.Done, (byte)ConsSapStatus.Rejected,
                        (int)ConsImportStatus.Prepared, (int)ConsImportStatus.Pending,
                        cycleStart.ToUniversalTime()).ToList();
                }
            }
            catch (Exception ex)
            {
                log.Error("Błąd odczytu transferów odrzuconych przez SAP.", ex);
                return 0;
            }

            var activeSources = connections.ToDictionary(c => c.id);
            int prepared = 0;
            foreach (var source in rejected.GroupBy(t => t.ConnectionId))
            {
                ConsExternalDBConnectionConfig connection;
                if (!activeSources.TryGetValue(source.Key, out connection))
                    continue;

                try
                {
                    // Procedury wybierają dane według dat, również daty modyfikacji. Zakres
                    // do początku cyklu obejmuje zarówno stary rekord, jak i późniejszą korektę.
                    using (DataSet data = ExecuteStoredProcedure(connection, source.Min(t => t.RangeStart), cycleStart))
                    {
                        if (data == null)
                            continue;
                        prepared += PrepareRejectedCards(data, connection.typDB ?? 0, source.ToList());
                    }
                }
                catch (Exception ex)
                {
                    log.Error("Błąd ponownego importu z konfiguracji Id=" + connection.id + ".", ex);
                }
            }

            return prepared;
        }

        private static int PrepareRejectedCards(DataSet data, int typDB, List<RejectedTransfer> rejected)
        {
            var requestedKeys = new HashSet<Tuple<int, int>>(rejected.Select(t => Tuple.Create(t.CaseId, t.PartyId)));
            var rows = data.Tables.Count == 0 ? Enumerable.Empty<DataRow>() : data.Tables[0].AsEnumerable();
            var cards = rows.Where(r => requestedKeys.Contains(GetSourceCardKey(r))).ToLookup(GetSourceCardKey);
            int prepared = 0;

            foreach (RejectedTransfer parent in rejected)
            {
                try
                {
                    var key = Tuple.Create(parent.CaseId, parent.PartyId);
                    if (!cards.Contains(key))
                    {
                        log.Warn("Źródło nie zwróciło odrzuconej karty dla transferu Id=" +
                            parent.TransferId + ". Ponowienie pozostaje do następnego cyklu.");
                        continue;
                    }

                    // Wyłącznie ta para identyfikatorów może pominąć zwykły test Done/Pending i hash.
                    ConsImportData item = MapImportItems(data, typDB, cards[key], null).Single();
                    ConsKartaTransfer child = CreatePreparedTransfer(parent.JobId, item);
                    if (TrySaveRetry(parent, child))
                    {
                        prepared++;
                        log.Info("Ponownie pobrano dane odrzuconego transferu Id=" + parent.TransferId +
                            ". Utworzono transfer Id=" + child.Id + ".");
                    }
                }
                catch (Exception ex)
                {
                    log.Error("Błąd odtwarzania odrzuconej karty dla transferu Id=" + parent.TransferId + ".", ex);
                }
            }

            return prepared;
        }

        private static bool TrySaveRetry(RejectedTransfer parent, ConsKartaTransfer child)
        {
            using (var context = new RupDBEntities())
            {
                var connection = (SqlConnection)context.Database.Connection;
                connection.Open();
                using (SqlTransaction transaction = connection.BeginTransaction())
                using (SqlCommand command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = @"
                        DECLARE @locked int;
                        DECLARE @created TABLE (Id int);
                        SELECT @locked = Id FROM dbo.ConsKartaTransfer WITH (UPDLOCK, HOLDLOCK) WHERE Id = @parentId;
                        INSERT dbo.ConsKartaTransfer (guidImport, idKomunikatu, status, idStronyWydzial,
                            idSprawyWydzial, dImportu, payload, hash, consJobItemId, retryOfTransferId)
                        OUTPUT inserted.Id INTO @created
                        SELECT @guidImport, @messageId, @p2, t.idStronyWydzial, t.idSprawyWydzial,
                               GETDATE(), @payload, @hash, job.Id, t.Id " + RejectedTransferQuery + @"
                          AND t.Id = @locked AND job.Id = @jobId AND cfg.id = @connectionId
                          AND t.idSprawyWydzial = @caseId AND t.idStronyWydzial = @partyId;
                        SELECT Id FROM @created;";
                    command.Parameters.AddWithValue("@parentId", parent.TransferId);
                    command.Parameters.AddWithValue("@p0", (int)ConsImportStatus.Done);
                    command.Parameters.AddWithValue("@p1", (byte)ConsSapStatus.Rejected);
                    command.Parameters.AddWithValue("@p2", (int)ConsImportStatus.Prepared);
                    command.Parameters.AddWithValue("@p3", (int)ConsImportStatus.Pending);
                    command.Parameters.AddWithValue("@jobId", parent.JobId);
                    command.Parameters.AddWithValue("@connectionId", parent.ConnectionId);
                    command.Parameters.AddWithValue("@caseId", parent.CaseId);
                    command.Parameters.AddWithValue("@partyId", parent.PartyId);
                    command.Parameters.AddWithValue("@guidImport", child.guidImport.Value);
                    command.Parameters.Add("@messageId", SqlDbType.NVarChar, 50).Value = child.idKomunikatu;
                    command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = child.payload;
                    command.Parameters.Add("@hash", SqlDbType.NVarChar, 512).Value = child.hash;
                    object id = command.ExecuteScalar();
                    transaction.Commit();
                    if (id == null || id == DBNull.Value)
                        return false;

                    child.Id = (int)id;
                    return true;
                }
            }
        }

        private sealed class RejectedTransfer
        {
            public int TransferId { get; set; }
            public int JobId { get; set; }
            public int ConnectionId { get; set; }
            public int CaseId { get; set; }
            public int PartyId { get; set; }
            public DateTime RangeStart { get; set; }
        }
    }
}
