#pragma once

#include <cstdint>

#include "eixo.hpp"
#include "tmc_driver.hpp"

/**
 * @brief Sequencias automaticas do eixo: referenciamento e ciclagem.
 *
 * Reune o que precisa de mais de um passo e de mais de um objeto. O Eixo sabe
 * mover e contar; o TMCDriver sabe configurar o chip e ler a carga. Nenhum dos
 * dois sabe conduzir uma sequencia que acelera, procura um batente, recua,
 * define a origem e devolve os ajustes ao que eram — isso mora aqui.
 *
 * Nao cria task propria. O main chama processar() em cadencia fixa, o que
 * mantem a decisao de nucleo e prioridade onde ela pertence.
 *
 * ---
 *
 * A REFERENCIA, E SO ELA
 *
 * Esta bancada tem uma referencia de posicao, nao duas. O motor gira sempre
 * para o mesmo lado, a castanha vai contra o corpo do motor, e aquele ponto e o
 * zero. Nada mais participa disso — em particular, a celula de carga nao.
 *
 * Houve aqui uma segunda rotina que procurava o prato de medicao encostando
 * nele e lendo a forca. Foi removida: o anteparo de deslocamento nao
 * pressiona o protetor contra o prato, apenas o libera sobre ele, entao a forca lida vem do proprio
 * protetor e nao serve para localizar nada. Misturar a celula com
 * posicionamento era resolver um problema que nao existe.
 *
 * ---
 *
 * AS DUAS POSICOES DE TRABALHO
 *
 * Estabelecido o zero, o ensaio acontece entre duas posicoes fixas, medidas em
 * milimetros a partir dele e digitadas uma unica vez:
 *
 *   AFASTADA   onde o anteparo de deslocamento esta longe do prato de medicao
 *   MEDICAO    onde ele devolve o protetor ao prato de carga
 *
 * Sao medidas da estrutura, nao parametros de ensaio: mudam se a bancada for
 * desmontada, e nao de um protetor para outro. Por isso vivem na memoria nao
 * volatil da placa, como a calibracao da celula, e nao num arquivo no PC.
 *
 * A posicao de medicao e tambem o LIMITE DE CURSO: o eixo nao tem o que fazer
 * alem dela, e passar dali seria ir contra o prato.
 *
 * ---
 *
 * SOBRE O REFERENCIAMENTO CONTRA O BATENTE
 *
 * O StallGuard4 do TMC2209 detecta travamento sem chave de fim de curso, lendo
 * a forca contraeletromotriz do motor. Serve a um unico ponto desta bancada: o
 * batente rigido do lado do motor.
 *
 * Tres armadilhas, todas pagas em bancada e todas tratadas aqui:
 *
 *   Armar cedo demais.   O StealthChop mede a resistencia da bobina sozinho nos
 *                        primeiros ciclos de movimento, e enquanto essa
 *                        autoescala trabalha a leitura de carga sobe de baixo
 *                        para cima sem relacao com o esforco. Medido: 14, 66,
 *                        76, 86, com o eixo solto o tempo todo. Quem avisa que
 *                        terminou e o PWM_SCALE_SUM parando de mudar.
 *
 *   Limiar impossivel.   O disparo ocorre abaixo do DOBRO do limiar, e precisa
 *                        ficar abaixo da carga de repouso. Acima dela o chip ve
 *                        o eixo como travado desde a partida, e o
 *                        referenciamento marca uma origem em lugar arbitrario
 *                        sem ter encostado em nada. A carga de repouso e medida
 *                        no armamento e conferida antes de armar.
 *
 *   Ler o pino uma vez.  O DIAG oscila mesmo com travamento firme, medido em
 *                        87,6 % do tempo alto numa condicao permanente, e some
 *                        de vez quando o eixo para. Travamento e evento, nao
 *                        estado: acumula-se, nao se consulta.
 *
 *   TCOOLTHRS adivinhado. E um limite de periodo, e o sentido engana: a
 *                        deteccao vale quando TSTEP <= TCOOLTHRS. Em vez de
 *                        calcular, le-se o TSTEP que o proprio chip mede em
 *                        regime e adota-se o dobro.
 */
class Rotinas
{
  public:
    enum class Estado : uint8_t
    {
      Ocioso,
      RefAcelerando,     ///< Movendo, ainda sem olhar a carga
      RefProcurando,     ///< Deteccao armada, aguardando o batente
      RefRecuando,       ///< Tocou; afastando antes de marcar a origem
      CicloIndoA,
      CicloPausaA,
      CicloIndoB,
      CicloPausaB,
    };

    /// Tempo minimo de movimento antes de considerar armar a deteccao.
    ///
    /// Piso, nao criterio. Quem decide e a convergencia da autoescala.
    static constexpr uint32_t ESTABILIZACAO_MS = 600;

    /// Tempo maximo esperando a autoescala assentar, em milissegundos.
    ///
    /// Passado disso, arma assim mesmo: melhor uma deteccao com leitura ainda
    /// imperfeita do que nenhuma, com o eixo seguindo contra o batente.
    static constexpr uint32_t ESTABILIZACAO_MAXIMA_MS = 3000;

    /// Intervalo entre leituras da autoescala durante o armamento.
    static constexpr uint32_t PERIODO_PWM_MS = 100;

    /// Leituras consecutivas parecidas que contam como autoescala assentada.
    static constexpr uint8_t LEITURAS_ESTAVEIS = 4;

    /// Limite de busca do batente. Alem disso, algo esta errado.
    static constexpr uint32_t BUSCA_MAXIMA_MS = 30000;

    /// Afastamento do batente antes de marcar a origem, em passos.
    static constexpr int32_t RECUO_PADRAO = 400;

    /// Velocidade de referenciamento, em passos por segundo.
    static constexpr uint16_t SPS_REFERENCIA = 600;

    /// Quanto o motor fica energizado na pausa de um extremo do ciclo.
    ///
    /// O mesmo tempo que o main da a qualquer parada: o bastante para a
    /// frenagem assentar o mecanismo, e dali em diante o motor sai do circuito.
    static constexpr uint32_t SOLTAR_NA_PAUSA_MS = 300;

    Rotinas(Eixo &eixo, TMCDriver &tmc);

    /**
     * @brief Procura o batente, afasta-se dele e adota o ponto como zero.
     *
     * Durante a busca a corrente cai para a de referenciamento e os limites de
     * curso sao suspensos — o movimento vai justamente para fora da faixa
     * conhecida. Ambos sao restaurados ao final, inclusive se a busca falhar.
     *
     * @param sentido Lado em que fica o batente: 1 ou -1.
     * @param sps     Velocidade de busca.
     * @param recuo   Passos a afastar do batente antes de marcar o zero.
     *
     * @return Falso se recusado. O motivo fica em ultima_recusa().
     */
    bool referenciar(int8_t sentido,
                     uint16_t sps   = SPS_REFERENCIA,
                     int32_t  recuo = RECUO_PADRAO);

    /**
     * @brief Vai e volta entre duas posicoes, um numero de vezes.
     *
     * @param pos_a    Primeira posicao, em passos.
     * @param pos_b    Segunda posicao, em passos.
     * @param ciclos   Quantidade de idas e voltas. Zero repete sem parar.
     * @param pausa_ms Espera em cada extremo.
     * @param sps      Velocidade do deslocamento.
     *
     * @return Falso se recusado. O motivo fica em ultima_recusa().
     */
    bool ciclar(int32_t pos_a, int32_t pos_b, uint16_t ciclos,
                uint32_t pausa_ms, uint16_t sps);

    /**
     * @brief Interrompe a sequencia em curso e devolve os ajustes.
     *
     * O eixo freia com rampa, entao a posicao continua valida.
     */
    void cancelar(void);

    /**
     * @brief Avanca a maquina de estados. Chamada em cadencia fixa.
     *
     * @param decorrido_ms Tempo desde a chamada anterior.
     */
    void processar(uint32_t decorrido_ms);

    bool     ocupado(void) const       { return estado_ != Estado::Ocioso; }
    uint16_t ciclos_feitos(void) const { return feitos_; }
    uint16_t ciclos_total(void) const  { return total_; }

    /// @return Codigo curto do estado, para a telemetria.
    uint8_t estado_codigo(void) const  { return (uint8_t)estado_; }

    const char *ultima_recusa(void) const { return recusa_; }

    /**
     * @brief Resultado da ultima sequencia.
     *
     * Vazio enquanto nenhuma foi concluida; caso contrario, uma frase curta
     * dizendo o que aconteceu ou por que desistiu.
     */
    const char *ultimo_resultado(void) const { return resultado_; }

    /// @return Verdadeiro se a ultima sequencia chegou ao que se propunha:
    ///         origem marcada, ou ciclagem completa. Cancelar nao conta.
    bool ultimo_ok(void) const { return ultimo_ok_; }

    /**
     * @brief Carga medida com o eixo livre no ultimo armamento.
     *
     * Zero enquanto nenhum referenciamento armou a deteccao. E o numero de que
     * o operador precisa para escolher o limiar: o ponto de disparo, que e o
     * dobro do limiar, tem de ficar ABAIXO deste valor.
     */
    uint16_t carga_livre(void) const { return carga_livre_; }

    // ----- A origem --------------------------------------------------------

    /**
     * @brief A origem da contagem corresponde a um ponto real do mecanismo.
     *
     * Existe porque o PC nao tem como saber isto por conta propria. Ao ligar, a
     * placa conta zero passos a partir de onde o eixo estiver, e esse zero nao
     * corresponde a lugar nenhum. A confirmacao de um comando chega quando ele
     * e aceito, nao quando termina, e a rotina volta ao estado parado tanto ao
     * concluir como ao desistir.
     */
    bool origem_valida(void) const;

    /**
     * @brief Adota a origem atual como valida sem ter referenciado.
     *
     * Caminho manual, para quando o referenciamento nao puder rodar: o operador
     * posiciona o eixo e afirma que ele esta na origem. Quem garante e ele, nao
     * a placa.
     */
    void adotar_origem_manual(void) { origem_marcada_ = true; }

    // ----- As posicoes de trabalho -----------------------------------------

    /**
     * @brief Grava as duas posicoes de trabalho, em passos da origem.
     *
     * Define o limite de curso junto: o teto passa a ser a propria posicao de
     * medicao, porque alem dela o eixo nao tem o que fazer.
     *
     * @return Falso se os valores nao fizerem sentido. O motivo fica em
     *         ultima_recusa().
     */
    bool definir_posicoes(int32_t afastada, int32_t medicao);

    int32_t posicao_afastada(void) const { return afastada_; }
    int32_t posicao_medicao(void) const  { return medicao_; }
    bool    posicoes_definidas(void) const { return posicoes_ok_; }

    /// Esquece as duas posicoes e desliga o limite superior junto.
    void esquecer_posicoes(void);

  private:
    Eixo      &eixo_;
    TMCDriver &tmc_;

    Estado   estado_ = Estado::Ocioso;
    uint32_t no_estado_ms_ = 0;

    // Referenciamento
    int8_t   sentido_ = -1;
    uint16_t sps_ref_ = SPS_REFERENCIA;
    int32_t  recuo_   = RECUO_PADRAO;

    /// Verdadeiro desde que um referenciamento concluiu, ou o operador afirmou.
    bool     origem_marcada_ = false;

    // Armamento da deteccao de batente
    uint32_t desde_pwm_ms_ = 0;
    uint8_t  pwm_anterior_ = 0;
    uint8_t  pwm_estaveis_ = 0;

    /// Carga medida com o eixo livre, no instante do armamento.
    uint16_t carga_livre_ = 0;

    /// O pino DIAG subiu em algum momento desde o armamento.
    bool     diag_subiu_ = false;

    // Posicoes de trabalho, em passos da origem
    int32_t  afastada_    = 0;
    int32_t  medicao_     = 0;
    bool     posicoes_ok_ = false;

    // Ajustes suspensos durante a busca, restaurados ao final
    uint16_t corrente_salva_ = 0;
    bool     piso_salvo_     = false;
    bool     teto_salvo_     = false;
    int32_t  teto_valor_     = 0;
    uint32_t tcool_salvo_    = 0;

    // Ciclagem
    int32_t  pos_a_     = 0;
    int32_t  pos_b_     = 0;
    uint16_t total_     = 0;
    uint16_t feitos_    = 0;
    uint32_t pausa_ms_  = 0;
    uint16_t sps_ciclo_ = Eixo::SPS_PADRAO;

    const char *recusa_    = "";
    const char *resultado_ = "";
    bool        ultimo_ok_ = false;

    void suspender_ajustes_(void);

    /**
     * @param origem_mudou Verdadeiro quando o referenciamento marcou um zero
     *        novo. O limite superior guardava uma distancia contada da origem
     *        anterior, entao deixa de valer sozinho — mas as posicoes de
     *        trabalho vieram deste mesmo batente e continuam valendo, e e delas
     *        que o teto volta.
     */
    void restaurar_ajustes_(bool origem_mudou = false);
    void encerrar_(const char *resultado, bool ok = false);
    void ir_para_(Estado novo);

    /**
     * @brief Desenergiza o motor parado na pausa de um extremo do ciclo.
     *
     * Fora de rotina, quem solta o motor parado e o main. Dentro dela o main
     * nao mexe — a rotina e dona do eixo do comeco ao fim —, entao a pausa
     * precisa soltar por conta propria, ou o motor ficaria energizado parado
     * durante toda a pausa, perturbando a celula como antes.
     */
    void soltar_na_pausa_(void);
};
