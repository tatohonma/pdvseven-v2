using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using a7D.PDV.BLL;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NFe.Classes.Informacoes.Destinatario;
using Estado = DFe.Classes.Entidades.Estado;

namespace a7D.PDV.Fiscal.NFCe
{
    internal static class EnderecoCnpj
    {
        private static readonly HttpClient Cliente = new HttpClient
        {
            BaseAddress = new Uri("https://brasilapi.com.br/"),
            Timeout = TimeSpan.FromSeconds(2),
            MaxResponseContentBufferSize = 1024 * 1024
        };

        private static readonly object Sincronizacao = new object();
        private static readonly Dictionary<string, Tuple<JObject, DateTimeOffset>> Cache =
            new Dictionary<string, Tuple<JObject, DateTimeOffset>>();
        private static readonly Dictionary<string, Task<JObject>> Consultas =
            new Dictionary<string, Task<JObject>>();
        private static readonly string[] CamposEndereco =
            { "logradouro", "numero", "complemento", "bairro", "municipio", "cep", "uf", "codigo_municipio_ibge" };
        private static DateTimeOffset suspensoAte;

        internal static string Normalizar(string documento)
        {
            var valor = documento.Trim().ToUpperInvariant();
            return Regex.IsMatch(valor, @"\A[0-9A-Z]{2}\.[0-9A-Z]{3}\.[0-9A-Z]{3}/[0-9A-Z]{4}-[0-9]{2}\z")
                ? valor.Replace(".", "").Replace("/", "").Replace("-", "")
                : valor;
        }

        internal static enderDest Obter(string cnpj, int? idPedido)
        {
            if (!Valido(cnpj))
            {
                Registrar("CNPJ inválido para consulta de endereço", idPedido);
                return null;
            }

            var dados = ObterDadosAsync(cnpj, idPedido).GetAwaiter().GetResult();
            return dados == null ? null : LerEndereco(dados);
        }

        private static bool Valido(string cnpj)
        {
            if (!Regex.IsMatch(cnpj, @"\A[0-9A-Z]{12}[0-9]{2}\z") || cnpj.All(c => c == cnpj[0]))
                return false;

            for (int posicao = 12; posicao <= 13; posicao++)
            {
                int soma = 0;
                for (int i = 0; i < posicao; i++)
                    soma += (cnpj[i] - '0') * (2 + (posicao - 1 - i) % 8);

                int resto = soma % 11;
                if (cnpj[posicao] - '0' != (resto < 2 ? 0 : 11 - resto))
                    return false;
            }

            return true;
        }

        private static async Task<JObject> ObterDadosAsync(string cnpj, int? idPedido)
        {
            Task<JObject> consulta;
            lock (Sincronizacao)
            {
                var agora = DateTimeOffset.UtcNow;
                if (Cache.TryGetValue(cnpj, out var entrada) && entrada.Item2 > agora)
                    return entrada.Item1;

                if (!Consultas.TryGetValue(cnpj, out consulta))
                {
                    if (agora < suspensoAte || Consultas.Count >= 4)
                        return null;

                    consulta = Task.Run(() => ConsultarAsync(cnpj, idPedido));
                    Consultas.Add(cnpj, consulta);
                }
            }

            try
            {
                return await consulta.ConfigureAwait(false);
            }
            finally
            {
                lock (Sincronizacao)
                {
                    if (Consultas.TryGetValue(cnpj, out var atual) && atual == consulta)
                        Consultas.Remove(cnpj);
                }
            }
        }

        private static async Task<JObject> ConsultarAsync(string cnpj, int? idPedido)
        {
            try
            {
                using (var resposta = await Cliente.GetAsync("cnpj/v1/" + cnpj).ConfigureAwait(false))
                {
                    if (resposta.IsSuccessStatusCode)
                    {
                        var json = await resposta.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var respostaCnpj = JObject.Parse(json);
                        var dados = new JObject();
                        foreach (var campo in CamposEndereco)
                            dados[campo] = respostaCnpj[campo];

                        if (LerEndereco(dados) != null)
                        {
                            Guardar(cnpj, dados, TimeSpan.FromHours(24));
                            return dados;
                        }

                        Guardar(cnpj, null, TimeSpan.FromMinutes(5));
                        Registrar("Endereço incompleto ou inválido na BrasilAPI", idPedido);
                        return null;
                    }

                    var status = (int)resposta.StatusCode;
                    if (status == 429 || status >= 500)
                    {
                        var retryAfter = resposta.Headers.RetryAfter;
                        var agora = DateTimeOffset.UtcNow;
                        Suspender(retryAfter?.Date ?? agora.Add(retryAfter?.Delta ?? TimeSpan.FromSeconds(30)));
                    }
                    else
                        Guardar(cnpj, null, TimeSpan.FromMinutes(5));

                    Registrar("BrasilAPI respondeu HTTP " + status, idPedido);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException
                || ex is JsonException || ex is XmlException || ex is System.IO.IOException)
            {
                Suspender(DateTimeOffset.UtcNow.AddSeconds(30));
                Registrar("Falha na consulta de endereço à BrasilAPI (" + ex.GetType().Name + ")", idPedido);
            }

            return null;
        }

        private static void Guardar(string cnpj, JObject dados, TimeSpan validade)
        {
            lock (Sincronizacao)
            {
                if (Cache.Count >= 512 && !Cache.ContainsKey(cnpj))
                    Cache.Remove(Cache.OrderBy(item => item.Value.Item2).First().Key);

                Cache[cnpj] = Tuple.Create(dados, DateTimeOffset.UtcNow.Add(validade));
            }
        }

        private static void Suspender(DateTimeOffset ate)
        {
            lock (Sincronizacao)
            {
                if (ate > suspensoAte)
                    suspensoAte = ate;
            }
        }

        private static enderDest LerEndereco(JObject dados)
        {
            string Campo(string chave) => dados[chave] is JValue valor
                ? XmlConvert.VerifyXmlChars(valor.ToString().Trim())
                : "";

            var uf = Campo("uf").ToUpperInvariant();
            var cep = Campo("cep").Replace("-", "");
            var logradouro = Campo("logradouro");
            var numero = Campo("numero");
            var complemento = Campo("complemento");
            var bairro = Campo("bairro");
            var municipio = Campo("municipio");

            if (!Enum.TryParse(uf, out Estado estado) || uf != estado.ToString() || uf.Length != 2 || uf == "EX"
                || !Regex.IsMatch(cep, @"\A[0-9]{8}\z")
                || !int.TryParse(Campo("codigo_municipio_ibge"), out int codigo)
                || codigo < 1000000 || codigo / 100000 != (int)estado
                || logradouro.Length < 2 || logradouro.Length > 60
                || numero.Length == 0 || numero.Length > 60
                || bairro.Length < 2 || bairro.Length > 60
                || municipio.Length < 2 || municipio.Length > 60
                || complemento.Length > 60)
                return null;

            return new enderDest
            {
                xLgr = logradouro,
                nro = numero,
                xCpl = complemento.Length == 0 ? null : complemento,
                xBairro = bairro,
                cMun = codigo,
                xMun = municipio,
                CEP = cep,
                UF = uf,
                cPais = 1058,
                xPais = "BRASIL"
            };
        }

        private static void Registrar(string motivo, int? idPedido)
        {
            try
            {
                Logs.Erro(new InvalidOperationException($"NFC-e: {motivo}. Pedido: {idPedido}."));
            }
            catch (Exception)
            {
                // Uma falha no log também deve permitir o fechamento da venda.
            }
        }
    }
}
