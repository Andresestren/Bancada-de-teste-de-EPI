using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace PainelTeste.Protocol;

/// <summary>
/// Acha a placa sozinha e mantém a conexão de pé.
/// </summary>
/// <remarks>
/// Substitui a escolha de porta e os botões de atualizar e de conectar. Ligar
/// o cabo basta: as portas são olhadas duas vezes por segundo, a da Espressif
/// é aberta, e a placa conta como conectada quando manda a primeira linha
/// íntegra do protocolo. Se ela reiniciar, for regravada ou perder o cabo, a
/// porta some, e a busca recomeça sozinha.
///
/// Roda numa thread própria. Abrir uma porta pode demorar, e feito na thread
/// da interface congelaria a janela justamente na hora em que alguém acabou de
/// ligar o cabo e está olhando para ela.
///
/// Escrito para uma placa, mas sem amarrar a uma: a busca trabalha com uma
/// lista de candidatas e conecta à primeira que se apresentar. Atender mais de
/// uma bancada ao mesmo tempo é estender esta classe, não reescrevê-la.
/// </remarks>
public sealed class ConexaoAutomatica : IDisposable
{
    /// <summary>Intervalo entre duas olhadas nas portas.</summary>
    private const int PERIODO_MS = 500;

    /// <summary>Prazo para a placa se apresentar depois de aberta a porta.</summary>
    /// <remarks>
    /// A telemetria rápida sai a 5 Hz, então em funcionamento normal a primeira
    /// linha chega em 200 ms. Três segundos cobrem a placa ainda terminando de
    /// iniciar, logo depois de ligada ou regravada.
    /// </remarks>
    private const int PRAZO_APRESENTACAO_MS = 3000;

    /// <summary>Silêncio que conta como placa perdida.</summary>
    /// <remarks>
    /// Vinte linhas rápidas seguidas sem chegar. Nada do que a placa faz segura
    /// a telemetria tanto tempo; uma placa travada, sim — e travada ela
    /// continua com a porta aberta, então só o silêncio denuncia.
    /// </remarks>
    private const int SILENCIO_MAXIMO_MS = 4000;

    /// <summary>Quanto deixar de lado uma porta que abriu e não respondeu.</summary>
    /// <remarks>
    /// Sem isto, uma porta que abre e não fala — outro ESP32 ligado ao PC, ou o
    /// carregador de inicialização no meio de uma gravação — seria reaberta
    /// duas vezes por segundo, para sempre.
    /// </remarks>
    private const int ESPERA_APOS_FALHA_MS = 5000;

    /// <summary>Intervalo entre perguntas enquanto a placa não se apresenta.</summary>
    private const int INTERVALO_PING_MS = 1000;

    private readonly LinkSerial _link;
    private readonly Thread     _laco;
    private readonly object     _trava = new();

    private volatile bool _rodando = true;
    private volatile bool _pausada;

    private readonly Dictionary<string, long> _deLado = new(StringComparer.OrdinalIgnoreCase);

    private long   _ultimaPergunta;
    private string _situacao = "";

    /// <summary>Disparado quando muda o que há para dizer sobre a conexão.</summary>
    /// <remarks>Chega na thread da conexão, e não na da interface.</remarks>
    public event Action<string>? SituacaoMudou;

    public ConexaoAutomatica(LinkSerial link)
    {
        _link = link;
        _laco = new Thread(Laco) { IsBackground = true, Name = "ConexaoAutomatica" };
    }

    /// <summary>A porta foi liberada e a busca está parada.</summary>
    public bool Pausada => _pausada;

    public void Iniciar() => _laco.Start();

    /// <summary>
    /// Solta a porta e para de procurar, até <see cref="Retomar"/>.
    /// </summary>
    /// <remarks>
    /// Existe para gravar o firmware com o programa aberto. A gravação precisa
    /// da porta só para ela, e a busca automática a tomaria de volta no meio
    /// do processo — o gravador reinicia o chip, a porta some e reaparece, e
    /// do lado de cá isso parece exatamente uma placa recém-ligada.
    /// </remarks>
    public void Pausar()
    {
        lock (_trava)
        {
            _pausada = true;
            _link.Desconectar();

            Informar("porta liberada");
        }
    }

    public void Retomar()
    {
        lock (_trava)
        {
            _deLado.Clear();
            _pausada = false;

            Informar("procurando a placa");
        }
    }

    public void Dispose()
    {
        _rodando = false;

        lock (_trava) _link.Desconectar();
    }

    private void Laco()
    {
        while (_rodando)
        {
            try
            {
                lock (_trava)
                {
                    if (_rodando && !_pausada) Passo();
                }
            }
            catch (Exception ex)
            {
                // Nada daqui pode derrubar a busca: ela é o que traz a placa
                // de volta. Erro conta como situação, e o laço segue.
                Informar($"erro na conexão: {ex.Message}");
            }

            Thread.Sleep(PERIODO_MS);
        }
    }

    private void Passo()
    {
        // A leitura caiu — cabo puxado, placa reiniciando. Fecha o que sobrou
        // e volta a procurar já na próxima volta.
        if (_link.PortaPerdida)
        {
            _link.Desconectar();
            Informar("placa desconectada — procurando");
            return;
        }

        if (_link.Conectado)
        {
            if (_link.MsSemLinha > SILENCIO_MAXIMO_MS)
            {
                var muda = _link.Porta;

                _link.Desconectar();
                PorDeLado(muda);
                Informar($"a placa em {muda} parou de responder");
                return;
            }

            Informar($"placa em {_link.Porta}");
            return;
        }

        // Porta aberta, à espera de a placa se apresentar.
        if (_link.PortaAberta)
        {
            if (_link.MsDesdeAbertura > PRAZO_APRESENTACAO_MS)
            {
                var calada = _link.Porta;

                _link.Desconectar();
                PorDeLado(calada);
                Informar($"{calada} não respondeu como a placa");
                return;
            }

            // A telemetria sozinha já confirma. A pergunta cobre um firmware
            // que ainda não começou a mandar.
            if (Environment.TickCount64 - _ultimaPergunta > INTERVALO_PING_MS)
            {
                _ultimaPergunta = Environment.TickCount64;
                _link.Identificar();
            }

            return;
        }

        var candidatas = LocalizadorPlaca.Candidatas()
                                         .Where(p => !EstaDeLado(p))
                                         .ToList();

        if (candidatas.Count == 0)
        {
            Informar("procurando a placa");
            return;
        }

        var porta = candidatas[0];

        try
        {
            Informar($"abrindo {porta}");

            _link.Conectar(porta);

            _ultimaPergunta = Environment.TickCount64;
            _link.Identificar();
        }
        catch (UnauthorizedAccessException)
        {
            // Outro programa está com ela: o monitor serial, o gravador. Não é
            // erro da placa, e insistir não adianta até ele soltar.
            PorDeLado(porta);
            Informar($"{porta} ocupada por outro programa");
        }
        catch (Exception ex)
        {
            PorDeLado(porta);
            Informar($"não abriu {porta}: {ex.Message}");
        }
    }

    private void PorDeLado(string porta)
    {
        if (porta.Length > 0) _deLado[porta] = Environment.TickCount64 + ESPERA_APOS_FALHA_MS;
    }

    private bool EstaDeLado(string porta)
    {
        if (!_deLado.TryGetValue(porta, out var ate)) return false;

        if (Environment.TickCount64 < ate) return true;

        _deLado.Remove(porta);
        return false;
    }

    /// <remarks>
    /// Sob a mesma trava da busca: a interface também informa, ao liberar e
    /// retomar a porta, e as duas threads não podem se atropelar aqui.
    /// </remarks>
    private void Informar(string situacao)
    {
        lock (_trava)
        {
            if (situacao == _situacao) return;

            _situacao = situacao;
            SituacaoMudou?.Invoke(situacao);
        }
    }
}
