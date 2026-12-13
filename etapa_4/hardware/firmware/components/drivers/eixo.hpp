#pragma once

#include <cstdint>

#include "driver/gptimer.h"
#include "esp_attr.h"
#include "freertos/FreeRTOS.h"

/**
 * @brief Eixo de passo com posicao contada e limites de curso.
 *
 * Esta classe substitui o gerador de pulsos em LEDC que havia antes. A troca
 * tem um motivo unico: o LEDC produz uma frequencia, nao uma quantidade. Ele
 * nao sabe quantos pulsos emitiu, entao nao existe posicao — so velocidade.
 *
 * Aqui cada pulso e emitido por uma interrupcao de temporizador e contabilizado
 * no mesmo lugar. A posicao e exata por construcao: conta o que de fato saiu
 * pelo pino, nao o que se pretendia mandar. Se o movimento for interrompido no
 * meio, a contagem reflete onde o eixo realmente parou.
 *
 * O temporizador importa. Gerar os pulsos num laco de task custaria um nucleo
 * inteiro em espera ocupada, e as demais tarefas — telemetria inclusive —
 * parariam justamente enquanto o eixo anda, que e quando se quer acompanhar a
 * posicao. Por interrupcao o custo e de alguns microssegundos por passo.
 *
 * ---
 *
 * Divisao de trabalho:
 *
 *   A interrupcao  alterna o pino, conta os passos e encerra o movimento no
 *                  destino. E curta e nao decide nada que possa esperar.
 *
 *   A task         conduz a rampa de aceleracao e determina o momento de
 *                  comecar a frear. Roda a cada poucos milissegundos, que e a
 *                  escala de tempo em que a velocidade muda.
 *
 * ---
 *
 * Sobre a referencia de posicao:
 *
 * A contagem e relativa. Zero e onde o operador disser que e, chamando
 * definir_zero() com o mecanismo na posicao de partida. Nao ha referenciamento
 * automatico — e deliberado. Um batente so pode ser procurado empurrando contra
 * ele, e nem todo mecanismo aceita isso.
 *
 * A referencia nao sobrevive a reinicializacao. Depois de energizar a placa a
 * posicao vale zero onde quer que o eixo esteja, e e preciso referenciar de
 * novo. Gravar a posicao em memoria nao resolveria: o eixo pode ter sido movido
 * com a placa desligada, e uma referencia errada e pior que referencia nenhuma.
 *
 * ---
 *
 * Sobre os limites de curso:
 *
 * Quando o zero fica em uma das extremidades do curso, como e o caso desta
 * bancada, o unico sentido seguro a partir dele e um so. O piso existe para
 * isso: com ele ativo a posicao nao pode ficar abaixo do valor marcado, e
 * qualquer comando que tentasse — sentido trocado, numero digitado errado —
 * e recusado antes de o motor se mexer.
 *
 * Essa protecao vale desde o instante em que a placa liga, porque a posicao
 * comeca em zero e o piso tambem. A unica forma de burla-la e religar com o
 * eixo fora da extremidade: a placa acreditara estar no zero sem estar, e o
 * piso guardara o lugar errado. Daí o habito de referenciar ao ligar.
 */
class Eixo
{
  public:
    /**
     * @brief Velocidade maxima aceita, em passos por segundo.
     *
     * O limite nao vem do temporizador, que suportaria bem mais, e sim do
     * conjunto motor e mecanismo. Ajustar conforme o ensaio.
     */
    /*
     * O MECANISMO
     *
     * Grandezas fisicas da bancada, nao ajustes. Um NEMA 17 de 1,8 graus da 200
     * passos por volta; o driver trabalha em 1/16; o fuso T8 avanca 2 mm por
     * volta — o 8 do nome e o diametro, nao o avanco, e confundir os dois erra
     * a escala por um fator de quatro.
     *
     * Daqui saem 1600 passos por milimetro, ou 0,625 um por passo.
     *
     * Ficam aqui, e nao numa tela de ajuste, porque mudar qualquer um deles
     * significa ter trocado uma peca do mecanismo — e nesse caso o firmware
     * precisa ser recompilado de qualquer modo. Enquanto moravam no PC havia
     * dois lugares com o mesmo numero, e nada garantindo que concordassem.
     */
    static constexpr uint16_t PASSOS_POR_VOLTA   = 200;
    static constexpr uint8_t  MICROSTEP          = 16;
    static constexpr float    AVANCO_POR_VOLTA_MM = 2.0f;

    static constexpr float PASSOS_POR_MM =
        PASSOS_POR_VOLTA * MICROSTEP / AVANCO_POR_VOLTA_MM;

    /// Curso mecanico util do fuso, em milimetros.
    static constexpr float CURSO_MM = 50.0f;

    /// @return Passos equivalentes a uma distancia em milimetros.
    static int32_t mm_para_passos(float mm)
    {
      return (int32_t)((mm * PASSOS_POR_MM) + (mm >= 0 ? 0.5f : -0.5f));
    }

    static constexpr uint16_t SPS_MAXIMO = 4000;

    /// Velocidade adotada quando nenhuma e informada.
    static constexpr uint16_t SPS_PADRAO = 800;

    /**
     * @param pin_step Pino de passo.
     * @param pin_dir  Pino de sentido.
     * @param pin_en   Pino de habilitacao, ativo em nivel baixo.
     *
     * O temporizador de hardware e escolhido pelo driver gptimer do ESP-IDF,
     * que aloca um livre; antes o indice era passado aqui.
     */
    Eixo(uint8_t pin_step, uint8_t pin_dir, uint8_t pin_en);

    /**
     * @brief Configura os pinos e o temporizador. Deixa o eixo parado e solto.
     *
     * @param sentido_invertido Troca a correspondencia entre o sinal do
     *        deslocamento e o nivel do pino DIR. Recuperado da memoria nao
     *        volatil pelo chamador, para que o sentido de avanco signifique
     *        sempre a mesma coisa no mecanismo.
     */
    void begin(bool sentido_invertido = false);

    // -----------------------------------------------------------------------
    // Movimento
    // -----------------------------------------------------------------------

    /**
     * @brief Desloca uma quantidade determinada de passos e para.
     *
     * O sinal indica o sentido. O movimento e assincrono: a funcao registra o
     * destino e retorna.
     *
     * @param passos Deslocamento desejado. Zero nao faz nada.
     * @param sps    Velocidade de regime, limitada a SPS_MAXIMO.
     *
     * @return Falso se recusado. O motivo fica em ultima_recusa().
     */
    bool mover(int32_t passos, uint16_t sps = SPS_PADRAO);

    /**
     * @brief Desloca ate uma posicao absoluta.
     *
     * @param destino Posicao desejada, na mesma referencia de posicao().
     * @param sps     Velocidade de regime.
     *
     * @return Falso se recusado. O motivo fica em ultima_recusa().
     */
    bool mover_para(int32_t destino, uint16_t sps = SPS_PADRAO);

    /**
     * @brief Gira ate parar() ou ate encontrar um limite.
     *
     * Com um limite ativo no sentido pedido, o giro vira um deslocamento ate
     * ele: o eixo freia e para no limite em vez de seguir indefinidamente.
     *
     * @param sentido Positivo ou negativo.
     * @param sps     Velocidade de regime.
     *
     * @return Falso se recusado. O motivo fica em ultima_recusa().
     */
    bool girar(int8_t sentido, uint16_t sps = SPS_PADRAO);

    /**
     * @brief Interrompe o movimento com desaceleracao.
     *
     * A posicao permanece valida: os passos dados durante a frenagem sao
     * contados como quaisquer outros.
     */
    void parar(void);

    /**
     * @brief Interrompe o movimento imediatamente, sem desacelerar.
     *
     * Em velocidade alta o rotor pode escorregar, e a posicao deixa de ser
     * confiavel — por isso a referencia e marcada como suspeita.
     */
    void abortar(void);

    /**
     * @brief Corta o movimento e desenergiza as bobinas.
     *
     * E a parada de seguranca: depois dela o motor nao consome nem aquece.
     * Custa a referencia so se houver movimento para cortar — parado, o fuso
     * autotravante segura o mecanismo e a posicao continua valendo. Ver
     * habilitar().
     */
    void desligar(void);

    // -----------------------------------------------------------------------
    // Posicao
    // -----------------------------------------------------------------------

    /// @return Posicao atual em passos, relativa ao zero definido.
    int32_t posicao(void) const;

    /// @return Destino do movimento em curso. Igual a posicao se parado.
    int32_t destino(void) const;

    /// @return Verdadeiro enquanto houver movimento.
    bool ocupado(void) const;

    /**
     * @brief Adota a posicao atual como zero da referencia.
     *
     * Nao movimenta o eixo: apenas zera a contagem onde ele estiver. O operador
     * leva o mecanismo a posicao de partida antes, com a mao ou com os comandos
     * de deslocamento.
     *
     * Os limites acompanham a mudanca, para continuarem marcando os mesmos
     * pontos fisicos depois que a origem se desloca.
     *
     * @return Falso se o eixo estiver em movimento — referenciar com o eixo
     *         andando produziria um zero em lugar indeterminado.
     */
    bool definir_zero(void);

    /**
     * @brief Referencia perdida desde o ultimo zero.
     *
     * Fica verdadeiro depois de uma parada abrupta, ou de soltar o eixo,
     * situacoes em que o mecanismo pode ter se movido sem que passos fossem
     * contados. A posicao continua sendo informada, mas deixou de merecer
     * confianca.
     */
    bool referencia_suspeita(void) const { return suspeita_; }

    // -----------------------------------------------------------------------
    // Sentido
    // -----------------------------------------------------------------------

    /**
     * @brief Troca a correspondencia entre o sinal do deslocamento e o giro.
     *
     * O sentido fisico depende de como as bobinas chegam ao driver, o que
     * nenhum software descobre sozinho. Determinado uma vez na bancada, este
     * ajuste faz o avanco significar sempre o mesmo movimento do mecanismo.
     *
     * @return Falso se o eixo estiver em movimento.
     */
    bool inverter_sentido(bool invertido);

    bool sentido_invertido(void) const { return invertido_; }

    // -----------------------------------------------------------------------
    // Limites de curso
    // -----------------------------------------------------------------------

    /**
     * @brief Define o limite inferior do curso.
     *
     * @param ativo Falso dispensa o limite.
     * @param valor Posicao minima admitida, em passos.
     */
    void definir_piso(bool ativo, int32_t valor = 0);

    /**
     * @brief Define o limite superior do curso.
     *
     * @param ativo Falso dispensa o limite.
     * @param valor Posicao maxima admitida, em passos.
     */
    void definir_teto(bool ativo, int32_t valor = 0);

    bool    piso_ativo(void) const { return piso_ativo_; }
    int32_t piso(void) const       { return piso_; }
    bool    teto_ativo(void) const { return teto_ativo_; }
    int32_t teto(void) const       { return teto_; }

    /**
     * @brief Motivo da ultima recusa.
     *
     * @return Texto curto, proprio para devolver ao operador. Cadeia vazia se
     *         o ultimo comando foi aceito.
     */
    const char *ultima_recusa(void) const { return recusa_; }

    // -----------------------------------------------------------------------
    // Habilitacao
    // -----------------------------------------------------------------------

    /**
     * @brief Energiza ou desenergiza as bobinas.
     *
     * Desenergizar parado nao custa a referencia nesta bancada: o fuso e
     * autotravante. Desenergizar em movimento custa, e a referencia e marcada
     * como suspeita — o rotor segue por inercia e escorrega passos sem conta.
     */
    void habilitar(bool ligado);

    bool habilitado(void) const { return habilitado_; }

    /// @return Velocidade instantanea, em passos por segundo.
    uint16_t velocidade(void) const { return sps_atual_; }

    // -----------------------------------------------------------------------
    // Execucao
    // -----------------------------------------------------------------------

    /**
     * @brief Conduz a rampa. Chamada periodicamente pela task do eixo.
     *
     * @param decorrido_ms Tempo desde a chamada anterior.
     */
    void processar(uint32_t decorrido_ms);

    /// Intervalo recomendado entre chamadas de processar().
    static constexpr uint32_t PERIODO_MS = 5;

  private:
    enum Fase : uint8_t { Parado, Acelerando, Regime, Desacelerando };

    const uint8_t pin_step_;
    const uint8_t pin_dir_;
    const uint8_t pin_en_;

    gptimer_handle_t timer_ = nullptr;

    /// Meio periodo do pulso em vigor, em microssegundos (um tique = 1 us).
    uint64_t meio_periodo_us_ = 0;

    /// O alarme do temporizador deve estar ligado (ha movimento em curso).
    /// Protegido pelo mux_, porque parar e mudar a cadencia acontecem em
    /// tarefas diferentes.
    bool alarme_ligado_ = false;

    // Compartilhado com a interrupcao. Inteiros de 32 bits sao lidos e escritos
    // em uma instrucao nesta arquitetura, entao a leitura de fora dispensa
    // protecao; as escritas em conjunto e que passam pelo mux.
    volatile int32_t  posicao_     = 0;
    volatile int32_t  restantes_   = 0;   ///< Passos ate o destino
    volatile bool     sem_destino_ = false;
    volatile bool     nivel_alto_  = false;
    volatile Fase     fase_        = Parado;

    /// Lido pela interrupcao a cada passo; so muda com o eixo parado.
    volatile int8_t sentido_ = 1;

    bool     habilitado_ = false;
    bool     suspeita_   = false;
    bool     invertido_  = false;
    uint16_t sps_alvo_   = 0;
    uint16_t sps_atual_  = 0;
    uint32_t acumulado_ms_ = 0;

    bool     piso_ativo_ = true;    ///< O zero e uma extremidade do curso
    int32_t  piso_       = 0;
    bool     teto_ativo_ = false;
    int32_t  teto_       = 0;

    const char *recusa_ = "";

    portMUX_TYPE mux_ = portMUX_INITIALIZER_UNLOCKED;

    /**
     * @brief Degrau de velocidade da rampa, em passos por segundo.
     *
     * Um motor de passo nao acelera o rotor de zero a uma velocidade alta no
     * tempo de um unico passo: perde sincronismo com o campo das bobinas e
     * vibra no lugar em vez de girar. A rampa mantem a aceleracao dentro do que
     * o conjunto suporta.
     */
    static constexpr uint16_t RAMPA_DEGRAU_SPS = 100;

    /// Velocidade inicial de partida, abaixo da qual nao vale rampar.
    static constexpr uint16_t SPS_PARTIDA = 200;

    void aplicar_sentido_(int8_t sentido);
    void aplicar_cadencia_(uint16_t sps);
    void ligar_alarme_(void);
    void encerrar_(void);
    bool iniciar_(int32_t passos, uint16_t sps, bool sem_destino);

    /// @return Passos necessarios para frear a partir da velocidade atual.
    int32_t passos_para_frear_(void) const;

    // Rodam na interrupcao; ficam na RAM interna (IRAM_ATTR na definicao, no
    // .cpp — repetir aqui criaria duas secoes conflitantes para a mesma funcao).
    static bool isr_estatica_(gptimer_handle_t timer,
                              const gptimer_alarm_event_data_t *evento,
                              void *contexto);
    void ao_disparar_(void);
};
