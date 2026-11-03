using a7D.PDV.DAL;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace a7D.PDV.Integracao.iFood
{
    public partial class IntegraIFood
    {
        // Publicado para o Caixa, sem compartilhar tokens nem bloquear o polling em caso de erro.
        private void AtualizarEstadoLojas()
        {
            try
            {
                var lojas = APIMerchant.List();
                PublicarEstadoLoja("ifood-integracao", "UNKNOWN");
                if (lojas == null) return;
                foreach (var loja in lojas)
                {
                    var estado = "UNKNOWN";
                    try
                    {
                        var status = APIMerchant.Status(loja.id);
                        estado = ClassificarEstadoLoja(status);
                    }
                    catch (Exception ex) { AddLog("Erro consultando loja " + loja.id + ": " + ex.Message); }
                    PublicarEstadoLoja(loja.id, estado);
                    // Compatibilidade com pedidos antigos sem merchantId: somente loja única.
                    if (lojas.Length == 1) PublicarEstadoLoja("ifood-integracao", estado);
                }
            }
            catch (Exception ex) { AddLog("Erro atualizando estado das lojas: " + ex.Message); }
        }

        private static string ClassificarEstadoLoja(Model.Merchant.Status[] status)
        {
            if (status == null || status.Length == 0) return "UNKNOWN";
            if (status.Any(s => s != null && (s.state == "OK" || s.state == "WARNING"))) return "OPEN";
            return status.All(s => s != null && s.state == "CLOSED") ? "CLOSED" : "UNKNOWN";
        }

        private void PublicarEstadoLoja(string identificacao, string estado)
        {
            using (var conn = new SqlConnection(DB.ConnectionString))
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"UPDATE tbTag WITH (UPDLOCK, HOLDLOCK)
                        SET Valor = @estado, DtInclusao = GETDATE()
                        WHERE GUIDIdentificacao = @guid AND Chave = 'ifood-loja-estado';
                        IF @@ROWCOUNT = 0 INSERT INTO tbTag (GUIDIdentificacao, Chave, Valor, DtInclusao)
                        VALUES (@guid, 'ifood-loja-estado', @estado, GETDATE());";
                    cmd.Parameters.AddWithValue("@guid", identificacao);
                    cmd.Parameters.AddWithValue("@estado", estado);
                    cmd.ExecuteNonQuery();
                    transaction.Commit();
                }
            }
        }

        public Boolean LojaAbertaSistema()
        {
            CaixaIFood = null;
            try
            {
                SqlDataAdapter da;
                DataSet ds = new DataSet();
                DataTable dt = new DataTable();

                String querySql = @"
				    SELECT
                        IDCaixa,
					    CASE
						    WHEN c.DtAbertura is null THEN  0
						    WHEN c.DtAbertura is not null THEN  1
					    END as 'Status Caixa'
				    FROM
					    tbCaixa c
				    WHERE
					    c.DtAbertura is not null
					    AND
					    c.DtFechamento is null
                        AND
                        c.IDPDV=@IDPDV
                ";

                da = new SqlDataAdapter(querySql, DB.ConnectionString);
                da.SelectCommand.Parameters.AddWithValue("@IDPDV", ConfigIFood.CaixaPDV);

                da.Fill(ds);
                dt = ds.Tables[0];

                if (dt.Rows.Count > 0)
                {
                    CaixaIFood = new PDV.Model.CaixaInformation
                    {
                        IDCaixa = Convert.ToInt32(dt.Rows[0]["IDCaixa"])
                    };

                    return true;
                }
                else
                {
                    AddLog("Loja do iFood fechada no sistema! (Verificar abertura de caixa)");
                    return false;
                }
            }
            catch (Exception ex)
            {
                AddLog("Erro na verificação da loja aberta no sistema: " + ex.Message);
                return false;
            }
        }

        public Boolean LojaAbertaIfood()
        {
            Boolean ret = false;
            Boolean lojaAberta = false;

            Model.Merchant.MerchantSummary[] listMerchant = APIMerchant.List();

            foreach (var merchant in listMerchant)
            {
                AddLog("Verificando loja " + merchant.name);

                lojaAberta = LojaAbertaIfood(merchant.id);
                if (lojaAberta)
                    ret = true;
            }

            return ret;
        }

        public Boolean LojaAbertaIfood(string merchantId)
        {
            try
            {
                Model.Merchant.Status status = APIMerchant.Status(merchantId)[0];

                if (status.state == "ERROR")
                {
                    Sleep(10);

                    status = APIMerchant.Status(merchantId)[0];
                }

                AddLog("Estado: " + status.state);
                if (status.state == "OK" || status.state == "WARNING")
                {
                    return true;
                }
                else if (status.state == "CLOSED")
                {
                    AddLog("Loja fechada no iFood!");
                    AddLog(JsonConvert.SerializeObject(status));

                    return false;
                }
                else
                {
                    AddLog("Loja fechada no iFood e com algum erro!");
                    AddLog(JsonConvert.SerializeObject(status));

                    return false;
                }
            }
            catch (Exception ex)
            {
                AddLog("Erro na verificação da loja aberta no iFood: " + ex.Message);
                return false;
            }
        }
    }
}
