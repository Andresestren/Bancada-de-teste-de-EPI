using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PainelTeste.Protocol;

/// <summary>
/// Comunicação com a placa por porta serial.
/// </summary>
/// <remarks>
/// Esta classe não conhece a interface gráfica. Ela apenas lê linhas, converte
/// em objetos e dispara eventos. Essa separação permite testar o protocolo sem
/// abrir janela, e trocar o transporte (serial por rede, por exemplo) mexendo
/// apenas aqui.
///
/// A leitura roda em uma thread própria porque <c>ReadLine</c> bloqueia até
/// chegar dado; feita na thread da interface, ela congelaria a janela.
/// </remarks>
public class LinkSerial : IDisposable
{
    // ----- A porta ---------------------------------------------------------
    //
    // A porta é aberta e fechada pela conexão automática, na thread dela, e
    // usada para escrever pela interface, em outra. Esta trava é o que impede
    // um comando de sair por uma porta que está sendo fechada no mesmo
    // instante.

    private readonly object _travaPorta = new();

    private SerialPort?   _porta;
    private Thread?       _leitor;
    private volatile bool _executando;

    /// <summary>A placa já mandou uma linha íntegra por esta porta.</summary>
    private volatile bool _confirmada;

    /// <summary>A leitura caiu — a porta sumiu — e falta fechar o que sobrou.</summary>
    private volatile bool _perdida;

    private long _abertaEm;
    private long _ultimaLinha;

    /// <summary>Disparado a cada telemetria recebida, com a linha crua junto.</summary>
    /// <remarks>
    /// A linha vai junto do objeto porque o objeto não guarda o que FALTAVA na
    /// linha. Um campo ausente no JSON vira zero em silêncio na desserialização,
    /// e sem o texto original não há como distinguir "a placa mandou zero" de
    /// "a placa não mandou". Essa diferença é o ponto de partida de qualquer
    /// investigação de valor que pisca.
    /// </remarks>
    public event Action<TelemetriaRapida, string>? RapidaRecebida;

    /// <summary>Disparado a cada telemetria lenta, uma vez por segundo.</summary>
    public event Action<TelemetriaLenta, string>? LentaRecebida;

    /// <summary>Disparado a cada confirmação de comando.</summary>
    public event Action<Confirmacao>? ConfirmacaoRecebida;

    /// <summary>Disparado quando a placa aparece ou some.</summary>
    /// <remarks>
    /// Aparecer é mandar a primeira linha íntegra do protocolo, e não a porta
    /// abrir. Porta aberta só diz que há um dispositivo do outro lado; quem diz
    /// que é a placa é ela responder. Antes, abrir a porta já contava como
    /// conectado — aceitável com alguém escolhendo a porta à mão, errado com a
    /// busca automática abrindo candidatas.
    /// </remarks>
    public event Action<bool>? ConexaoAlterada;

    /// <summary>Disparado em qualquer falha de comunicação.</summary>
    public event Action<string>? Falha;

    /// <summary>A placa está do outro lado e respondendo.</summary>
    public bool Conectado => _confirmada;

    /// <summary>Há uma porta aberta, confirmada ou ainda à espera da placa.</summary>
    public bool PortaAberta
    {
        get { lock (_travaPorta) return _porta != null && !_perdida; }
    }

    /// <summary>A leitura caiu e a porta precisa ser fechada.</summary>
    public bool PortaPerdida => _perdida;

    /// <summary>A porta em uso, ou vazio.</summary>
    public string Porta { get; private set; } = "";

    /// <summary>Milissegundos desde que a porta foi aberta.</summary>
    public long MsDesdeAbertura => Environment.TickCount64 - Interlocked.Read(ref _abertaEm);

    /// <summary>Milissegundos desde a última linha íntegra.</summary>
    public long MsSemLinha => Environment.TickCount64 - Interlocked.Read(ref _ultimaLinha);

    /// <summary>
    /// Abre a porta e inicia a thread de leitura.
    /// </summary>
    /// <remarks>
    /// Não anuncia conexão: isso espera a placa se apresentar. Ver
    /// <see cref="ConexaoAlterada"/>.
    /// </remarks>
    /// <param name="nomePorta">Nome da porta, por exemplo "COM5".</param>
    public void Conectar(string nomePorta)
    {
        lock (_travaPorta)
        {
            Fechar();

            // O baudrate é ignorado no USB CDC: a taxa real é a do barramento
            // USB. O valor existe apenas porque a API o exige.
            var porta = new SerialPort(nomePorta, 115200)
            {
                NewLine      = "\n",
                ReadTimeout  = 500,
                WriteTimeout = 500,
                DtrEnable    = true
            };

            porta.Open();

            _porta      = porta;
            Porta       = nomePorta;
            _perdida    = false;
            _confirmada = false;

            var agora = Environment.TickCount64;
            Interlocked.Exchange(ref _abertaEm,    agora);
            Interlocked.Exchange(ref _ultimaLinha, agora);

            _executando = true;
            _leitor = new Thread(() => LacoLeitura(porta)) { IsBackground = true, Name = "LeituraSerial" };
            _leitor.Start();
        }
    }

    /// <summary>
    /// Encerra a leitura e fecha a porta.
    /// </summary>
    /// <remarks>
    /// Só anuncia a desconexão se a placa chegou a ser anunciada. Fechar uma
    /// candidata que não respondeu não é perder a placa.
    /// </remarks>
    public void Desconectar()
    {
        bool avisar;

        lock (_travaPorta)
        {
            avisar = _confirmada;
            Fechar();
        }

        if (avisar) ConexaoAlterada?.Invoke(false);
    }

    /// <summary>Fecha a porta e a leitura, sem anunciar nada. Chamar com a trava.</summary>
    private void Fechar()
    {
        _executando = false;
        _confirmada = false;

        // Fecha antes de esperar a leitura: com a porta fechada o ReadLine
        // desiste na hora, em vez de esperar o próprio prazo.
        if (_porta != null)
        {
            try
            {
                if (_porta.IsOpen) _porta.Close();
            }
            catch (Exception) { /* porta já removida pelo sistema */ }

            try { _porta.Dispose(); } catch (Exception) { /* idem */ }

            _porta = null;
        }

        if (_leitor != null && _leitor != Thread.CurrentThread) _leitor.Join(1000);
        _leitor = null;

        _perdida = false;
        Porta    = "";
    }

    private void LacoLeitura(SerialPort porta)
    {
        while (_executando)
        {
            try
            {
                string linha = porta.ReadLine().Trim();
                if (linha.Length == 0) continue;

                Interpretar(linha);
            }
            catch (TimeoutException)
            {
                // Normal: nenhuma mensagem no intervalo. Segue aguardando.
            }
            catch (Exception ex)
            {
                // A porta USB CDC desaparece quando a placa reinicia, porque quem
                // cria o dispositivo USB é o próprio chip. Aqui só se marca a
                // perda; quem fecha o que sobrou e volta a procurar é a conexão
                // automática.
                if (_executando)
                {
                    var eraConfirmada = _confirmada;

                    _confirmada = false;
                    _perdida    = true;

                    Falha?.Invoke($"Conexão perdida: {ex.Message}");

                    if (eraConfirmada) ConexaoAlterada?.Invoke(false);
                }

                return;
            }
        }
    }

    /// <summary>
    /// Confere a soma de verificação que fecha cada linha.
    /// </summary>
    /// <remarks>
    /// Existe porque uma linha mutilada continuava sendo JSON válido.
    ///
    /// A USB CDC da placa perdia um pedaço do MEIO da linha quando o buffer de
    /// saída enchia, e o que sobrava remendava com o final. Medido na bancada:
    /// <c>"pos":16000,"dest":16000,...,"pson":1</c> virou <c>"son":1</c>, e
    /// numa outra linha <c>"pos":16</c> emendou com <c>0,"inv":0</c> — o eixo
    /// parado em 16000 passos reportando posição ZERO, com toda a aparência de
    /// leitura boa.
    ///
    /// O erro do lado de cá foi presumir que JSON válido é JSON íntegro. Um
    /// campo ausente vira zero em silêncio na desserialização, e um campo com
    /// valor remendado é pior ainda: não há como notar. A soma resolve os dois
    /// — a linha ou bate, ou não entra.
    ///
    /// Linha sem <c>ck</c> é aceita de propósito, para que um firmware antigo
    /// continue conversando com um programa novo. O contador de recusadas é
    /// quem conta a história.
    /// </remarks>
    private bool SomaConfere(string linha)
    {
        const string marca = ",\"ck\":\"";

        var i = linha.LastIndexOf(marca, StringComparison.Ordinal);
        if (i < 0) return true;          // firmware sem soma: segue o jogo

        var fim = linha.IndexOf('"', i + marca.Length);
        if (fim < 0) return false;

        var declarada = linha.Substring(i + marca.Length, fim - i - marca.Length);

        // O que a placa somou foi a linha SEM o campo ck, fechada em "}".
        var corpo = linha.Substring(0, i) + "}";

        ushort soma = 0;
        foreach (var c in corpo) soma = unchecked((ushort)(soma + (byte)c));

        return soma.ToString("X4") == declarada;
    }

    private void Interpretar(string linha)
    {
        // Linha mutilada no caminho: descartada sem barulho. A seguinte chega
        // em 200 ms, e um número remendado na tela seria pior que um quadro a
        // menos.
        if (!SomaConfere(linha)) return;

        try
        {
            using var doc = JsonDocument.Parse(linha);

            var eAck        = doc.RootElement.TryGetProperty("ack", out _);
            var eTelemetria = doc.RootElement.TryGetProperty("tp", out var tipo);

            // Só conta o que é do protocolo. Um JSON qualquer, vindo de outro
            // aparelho na mesma porta, não pode passar por placa.
            if (!eAck && !eTelemetria) return;

            Interlocked.Exchange(ref _ultimaLinha, Environment.TickCount64);

            if (!_confirmada && _executando)
            {
                _confirmada = true;
                ConexaoAlterada?.Invoke(true);
            }

            if (eAck)
            {
                var ack = JsonSerializer.Deserialize<Confirmacao>(linha);
                if (ack != null) ConfirmacaoRecebida?.Invoke(ack);
            }
            else
            {
                // O campo "tp" diz qual das duas linhas chegou. Despachar pela
                // presença de algum campo característico funcionaria, mas
                // quebraria em silêncio no dia em que a divisão mudasse.
                if (tipo.GetInt32() == 1)
                {
                    var r = JsonSerializer.Deserialize<TelemetriaRapida>(linha);
                    if (r != null) RapidaRecebida?.Invoke(r, linha);
                }
                else
                {
                    var l = JsonSerializer.Deserialize<TelemetriaLenta>(linha);
                    if (l != null) LentaRecebida?.Invoke(l, linha);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException
                                      or InvalidOperationException
                                      or FormatException)
        {
            // Linha malformada: descartada, como a de soma errada.
            //
            // As duas outras exceções são de campo com o tipo errado — um "tp"
            // que não é número. Deixadas subir, chegariam ao laço de leitura,
            // que as tomaria por porta perdida e derrubaria a conexão por causa
            // de uma linha.
        }
    }

    /// <summary>
    /// Envia um objeto serializado como JSON, seguido de nova linha.
    /// </summary>
    /// <remarks>
    /// Envia com a porta aberta, mesmo antes de a placa se apresentar: é por
    /// aqui que sai a pergunta que a faz se apresentar.
    /// </remarks>
    public void Enviar(object comando)
    {
        lock (_travaPorta)
        {
            if (_porta == null || _perdida) return;

            try
            {
                string json = JsonSerializer.Serialize(comando);
                _porta.Write(json + "\n");
            }
            catch (Exception ex)
            {
                Falha?.Invoke($"Falha ao enviar: {ex.Message}");
            }
        }
    }

    // Atalhos para os comandos do protocolo

    public void DefinirLed(byte r, byte g, byte b)
        => Enviar(new { cmd = "led", r, g, b });

    /// <summary>Pede um novo zero da célula, promediado na placa.</summary>
    /// <remarks>
    /// A placa desliga o motor antes de começar — energizado ele perturba a
    /// leitura — e responde "iniciada" na hora. O resultado chega depois, num
    /// segundo ack, porque o trabalho leva cinco segundos.
    /// </remarks>
    /// <param name="amostras">
    /// Conversões a promediar. A 10 SPS, 50 amostras são 5 s. Zero usa o
    /// padrão da placa.
    /// </param>
    public void Tarar(int amostras = 0)
    {
        if (amostras > 0) Enviar(new { cmd = "tare", amostras });
        else              Enviar(new { cmd = "tare" });
    }

    /// <summary>
    /// Define a escala a partir de uma massa conhecida, em gramas.
    /// </summary>
    /// <remarks>
    /// Exige que a tara tenha sido feita antes, com a bancada descarregada, e
    /// que a massa esteja apoiada no momento da chamada.
    /// </remarks>
    public void Calibrar(double massaGramas)
        => Enviar(new { cmd = "cal", g = massaGramas });

    /// <summary>Descarta a calibração gravada na placa.</summary>
    public void LimparCalibracao() => Enviar(new { cmd = "calclear" });

    /// <summary>
    /// Ajusta a corrente de regime das bobinas, em miliamperes.
    /// </summary>
    /// <remarks>
    /// É a proteção do mecanismo enquanto o curso não é conhecido: reduzida, o
    /// motor escorrega ao encostar em algo em vez de forçar o conjunto. O teto
    /// é imposto pelo divisor analógico de VREF na placa.
    /// </remarks>
    public void DefinirCorrente(int miliamperes)
        => Enviar(new { cmd = "corrente", ma = miliamperes });

    /// <summary>Afastamento padrão do batente antes de marcar o zero, em passos.</summary>
    /// <remarks>Igual ao do firmware.</remarks>
    public const int RECUO_PADRAO = 400;

    /// <summary>
    /// Procura o batente, afasta-se dele e adota o ponto como zero.
    /// </summary>
    /// <remarks>
    /// Durante a busca a placa reduz a corrente e suspende os limites de
    /// curso, porque o movimento vai justamente para fora da faixa conhecida.
    /// Ambos voltam ao final, com ou sem sucesso.
    ///
    /// Chamado só por <see cref="Modelo.Ajustes.Referenciar"/>, que decide o
    /// sentido. Os campos vão sempre: zero, na placa, cai no padrão dela
    /// (600 passos/s e 400 passos de recuo), nunca em "não afastar". Antes, um
    /// recuo zero fazia este método omitir também a velocidade, e o pedido dos
    /// preparativos do ensaio saía sempre na velocidade padrão.
    /// </remarks>
    /// <param name="sentido">Lado em que fica o batente: 1 ou -1.</param>
    /// <param name="passosPorSegundo">Velocidade da busca.</param>
    /// <param name="recuo">Afastamento do batente antes de marcar o zero.</param>
    public void Referenciar(int sentido, int passosPorSegundo, int recuo) =>
        Enviar(new { cmd = "referenciar", sentido, sps = passosPorSegundo, recuo });

    /// <summary>
    /// Grava as duas posições de trabalho, em milímetros da origem.
    /// </summary>
    /// <remarks>
    /// Digitadas uma vez e guardadas na memória da placa, como a calibração da
    /// célula. São medidas da estrutura: mudam se a bancada for desmontada, e
    /// não de um protetor para outro.
    ///
    /// A posição de medição é também o limite de curso — além dela o eixo não
    /// tem o que fazer, e passar dali seria ir contra a célula.
    /// </remarks>
    /// <param name="afastadaMm">Onde o anteparo de deslocamento fica longe do prato.</param>
    /// <param name="medicaoMm">Onde o protetor é solto sobre o prato.</param>
    public void DefinirPosicoes(double afastadaMm, double medicaoMm)
        => Enviar(new { cmd = "pos", afastada = afastadaMm, medicao = medicaoMm });

    /// <summary>Esquece as duas posições e desliga o limite de curso junto.</summary>
    public void LimparPosicoes() => Enviar(new { cmd = "posclear" });

    /// <summary>
    /// Ajusta a corrente usada durante o referenciamento, em miliamperes.
    /// </summary>
    /// <remarks>
    /// Mexer nela muda a carga de repouso do StallGuard, então o limiar medido
    /// deixa de valer e precisa ser remedido.
    /// </remarks>
    public void DefinirCorrenteReferencia(int miliamperes)
        => Enviar(new { cmd = "corrref", ma = miliamperes });

    /// <summary>
    /// Vai e volta entre duas posições, um número de vezes.
    /// </summary>
    /// <remarks>
    /// A sequência roda na placa, não aqui. São doze ciclos por amostra, e uma
    /// queda do enlace USB no meio invalidaria o condicionamento.
    /// </remarks>
    public void Ciclar(int posicaoA, int posicaoB, int ciclos,
                       int pausaMs, int passosPorSegundo)
        => Enviar(new { cmd = "ciclar", a = posicaoA, b = posicaoB,
                        n = ciclos, pausa = pausaMs, sps = passosPorSegundo });

    /// <summary>Interrompe a sequência em curso.</summary>
    public void CancelarRotina() => Enviar(new { cmd = "cancelar" });

    /// <summary>
    /// Ajusta o limiar de disparo do StallGuard.
    /// </summary>
    /// <remarks>
    /// O chip compara a carga com o <em>dobro</em> deste valor, então o ponto
    /// de disparo fica em 2 × limiar.
    /// </remarks>
    public void DefinirLimiarCarga(int limiar)
        => Enviar(new { cmd = "sg", thrs = limiar });

    /// <summary>Verifica se o driver responde pela UART.</summary>
    public void TestarDriver() => Enviar(new { cmd = "tmcping" });

    /// <summary>
    /// Corta o movimento e desenergiza as bobinas.
    /// </summary>
    /// <remarks>
    /// É a parada de segurança. Com o eixo parado não custa a referência — o
    /// fuso é autotravante —; em movimento, custa, e a placa marca isso.
    ///
    /// Parado, a placa já solta o motor sozinha em 300 ms. Este comando serve
    /// para soltar na hora.
    /// </remarks>
    public void DesligarMotor() => Enviar(new { cmd = "off" });

    /// <summary>
    /// Adota a posição atual como zero da referência.
    /// </summary>
    /// <remarks>
    /// Não movimenta o eixo: apenas zera a contagem onde ele estiver. Recusado
    /// pela placa se o eixo estiver em movimento.
    /// </remarks>
    public void DefinirZero() => Enviar(new { cmd = "zero" });

    /// <summary>
    /// Desloca uma quantidade de passos. O sinal indica o sentido.
    /// </summary>
    public void Mover(int passos, int passosPorSegundo)
        => Enviar(new { cmd = "mover", passos, sps = passosPorSegundo });

    /// <summary>
    /// Desloca até uma posição absoluta, na referência do zero definido.
    /// </summary>
    public void MoverPara(int posicao, int passosPorSegundo)
        => Enviar(new { cmd = "mover", para = posicao, sps = passosPorSegundo });

    /// <summary>
    /// Interrompe o movimento.
    /// </summary>
    /// <param name="agora">
    /// Verdadeiro corta os pulsos na hora, sem desacelerar. O rotor pode
    /// escorregar, e a placa passa a reportar a referência como suspeita.
    /// </param>
    public void Parar(bool agora = false) => Enviar(new { cmd = "parar", agora });

    /// <summary>
    /// Troca o lado para o qual o deslocamento positivo gira.
    /// </summary>
    /// <remarks>
    /// Gravado na memória não volátil da placa: o ajuste sobrevive a desligar
    /// e a regravar o firmware, porque é propriedade do mecanismo e não do
    /// programa.
    /// </remarks>
    public void DefinirSentido(bool invertido)
        => Enviar(new { cmd = "sentido", inv = invertido });

    public void ZerarContagemBotoes() => Enviar(new { cmd = "btnreset" });

    public void Identificar() => Enviar(new { cmd = "ping" });

    public void Dispose() => Desconectar();
}
