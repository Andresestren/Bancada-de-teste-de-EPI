#pragma once

#include <cstdint>

#include "memoria_nvs.hpp"
#include "ads1232.hpp"

/**
 * @brief Medidor de forca: celula de carga com tara e calibracao, em gramas e
 *        newtons.
 *
 * Esta classe da significado as contagens entregues pelo ADS1232. A separacao
 * importa: a logica de calibracao pode ser exercitada sem celula conectada, e
 * uma eventual troca do conversor nao a afeta.
 *
 * A calibracao e feita em dois pontos:
 *
 *   1. Tara, com a bancada descarregada, define o zero de referencia
 *   2. Massa conhecida apoiada define a escala, em contagens por grama
 *
 * Ambos os parametros sao gravados em memoria nao volatil e sobrevivem a
 * reinicializacao e a regravacao do firmware — sem isso seria preciso
 * recalibrar a cada ciclo de desenvolvimento.
 *
 * A grandeza de referencia e a massa, porque e o que existe como padrao
 * rastreavel na bancada. A forca e derivada dela pela aceleracao da gravidade,
 * e vale apenas enquanto a carga for aplicada na vertical.
 */
class MedidorForca
{
  public:
    /// Aceleracao da gravidade adotada na conversao de massa para forca.
    static constexpr float G = 9.80665f;

    /**
     * @brief Variacao minima de contagens aceita em uma calibracao.
     *
     * Protege contra calibrar sem massa apoiada ou com a celula sem resposta:
     * um delta proximo de zero produziria uma escala absurda e leituras sem
     * qualquer significado.
     */
    static constexpr int32_t DELTA_MINIMO = 500;

    /**
     * @brief Construtor.
     *
     * @param adc Conversor ja instanciado. Recebido por referencia para que a
     *            classe nao dependa de uma instancia global.
     */
    explicit MedidorForca(ADS1232 &adc);

    /// Configura o conversor e recupera a calibracao gravada.
    void begin(void);

    /**
     * @brief Processa uma conversao, se houver alguma disponivel.
     *
     * @return Verdadeiro se uma nova amostra foi incorporada.
     */
    bool atualizar(void);

    /// @return Ultima leitura em gramas.
    float gramas(void) const { return gramas_; }

    /// @return Ultima leitura convertida em newtons.
    float newtons(void) const { return gramas_ * G / 1000.0f; }

    /// @return Ultima leitura filtrada, em contagens, ja descontada da tara.
    int32_t contagens(void) const { return contagens_ - zero_; }

    // ----- Tara em segundo plano -----------------------------------------
    //
    // A tara acima bloqueia quem a chama por segundos e le o ADC por fora da
    // task de forca, que e a dona dele. Com as duas disputando, cada uma
    // fica com parte das conversoes: a tara demora o dobro do previsto e a
    // leitura ao vivo perde amostras. Com 16 amostras isso ja acontecia, e
    // esticar para cinco segundos so pioraria.
    //
    // A versao abaixo nao le nada por conta propria. Ela e alimentada de
    // dentro de atualizar(), uma conversao por vez, pela unica task que fala
    // com o ADC. Nada bloqueia, nada disputa, e o progresso pode ser mostrado
    // enquanto anda.

    /// Quantas conversoes cabem numa tara. A 10 SPS, 50 amostras sao 5 s.
    static constexpr uint8_t TARA_AMOSTRAS_MAX = 64;

    /// Conversoes jogadas fora antes de comecar a somar.
    static constexpr uint8_t TARA_DESCARTES = 5;

    /// Resultado da ultima tara em segundo plano.
    enum class Tara : uint8_t
    {
      Ociosa,       ///< Nada em andamento
      Descartando,  ///< Deixando a ponte acomodar
      Coletando,    ///< Juntando amostras
      Concluida,    ///< Terminou bem; aguarda alguem recolher o resultado
      Falhou,       ///< Nao juntou amostras suficientes
    };

    /**
     * @brief Agenda uma tara para acontecer dentro de atualizar().
     *
     * Pode ser chamada de qualquer task: nao toca no ADC.
     *
     * @param amostras Conversoes a promediar, limitado a TARA_AMOSTRAS_MAX.
     */
    void pedir_tara(uint8_t amostras);

    /// @return Verdadeiro enquanto uma tara agendada esta em andamento.
    bool tarando(void) const
    {
      return fase_tara_ == Tara::Descartando || fase_tara_ == Tara::Coletando;
    }

    /// @return Andamento da tara em curso, de 0 a 100.
    uint8_t tara_progresso(void) const;

    /**
     * @brief Recolhe o desfecho de uma tara terminada.
     *
     * Devolve Concluida ou Falhou uma unica vez e volta a Ociosa, para que
     * quem acompanha nao anuncie o mesmo resultado duas vezes.
     */
    Tara recolher_tara(void);

    /// @return Amostras que entraram na media da ultima tara.
    uint8_t tara_usadas(void) const { return tara_usadas_; }

    /// @return Amostras descartadas por destoarem das demais.
    uint8_t tara_rejeitadas(void) const { return tara_rejeitadas_; }

    /**
     * @brief Define a escala a partir de uma massa conhecida.
     *
     * Deve ser chamado com a massa ja apoiada e com a tara feita previamente,
     * sem a massa.
     *
     * @param massa_g Massa de referencia, em gramas.
     *
     * @return Falso se a massa for invalida, se nao houver leituras, ou se a
     *         variacao em relacao ao zero for pequena demais para ser confiavel.
     */
    bool calibrar(float massa_g);

    /// Descarta a calibracao gravada e volta a operar em contagens.
    void limpar(void);

    /**
     * @brief Leituras descartadas por nao corresponderem a medicao.
     *
     * Um numero que cresce continuamente indica que a rotina de leitura esta
     * encontrando a linha em repouso — sinal de que a espera pela liberacao do
     * DOUT nao esta surtindo efeito.
     */
    uint32_t descartadas(void) const { return descartadas_; }

    bool    calibrada(void) const { return valida_; }
    int32_t zero(void) const      { return zero_; }

    /// @return Contagens por grama. Zero enquanto nao houver calibracao.
    float escala(void) const      { return escala_; }

  private:
    ADS1232 &adc_;

    int32_t zero_      = 0;       ///< Contagens correspondentes a massa nula
    float   escala_    = 0.0f;    ///< Contagens por grama
    bool    valida_    = false;   ///< Falso enquanto nunca calibrada

    int32_t  contagens_   = 0;
    float    gramas_      = 0.0f;
    uint32_t descartadas_ = 0;

    MemoriaNvs nvs_;
    /// Nome do espaco na memoria nao volatil onde ficam o zero e a escala.
    static constexpr const char *ESPACO = "forca";

    void recalcular_(void);
    void salvar_(void);

    /**
     * @brief Promedia um numero de conversoes filtradas.
     *
     * @param amostras Quantidade desejada.
     * @param saida    Recebe a media apurada.
     *
     * @return Falso se nenhuma conversao ficou disponivel.
     */
    bool media_(uint8_t amostras, int32_t &saida);

    // ----- Estado da tara em segundo plano -------------------------------

    Tara    fase_tara_       = Tara::Ociosa;
    uint8_t tara_pedidas_    = 0;   ///< Quantas amostras esta tara quer
    uint8_t tara_contadas_   = 0;   ///< Quantas ja entraram no buffer
    uint8_t tara_descartadas_= 0;   ///< Conversoes jogadas fora no comeco
    uint8_t tara_usadas_     = 0;   ///< Entraram na media final
    uint8_t tara_rejeitadas_ = 0;   ///< Saíram por destoar

    int32_t tara_buffer_[TARA_AMOSTRAS_MAX];

    /// Alimenta a tara com uma conversao crua. Chamada so de atualizar().
    void alimentar_tara_(int32_t bruto);

    /// Fecha a tara: media robusta, grava o zero e recalcula.
    void concluir_tara_(void);

    /**
     * @brief Media que ignora os pontos fora do padrao.
     *
     * Uma celula de carga solta um valor absurdo de vez em quando — um toque
     * na bancada, uma interferencia, um quadro mal lido. Numa media simples
     * um unico ponto desses puxa o zero inteiro, e o zero errado contamina
     * todas as medicoes que vierem depois.
     *
     * O criterio e a mediana e o desvio absoluto mediano (MAD), e nao a media
     * e o desvio padrao: media e desvio padrao sao eles proprios arrastados
     * pelo ponto absurdo que deveriam denunciar. A mediana nao se move por
     * causa de um valor extremo, e por isso enxerga o intruso.
     *
     * @param dados       Amostras cruas.
     * @param n           Quantas sao.
     * @param saida       Recebe a media dos pontos aceitos.
     * @param usadas      Recebe quantos pontos entraram.
     * @param rejeitadas  Recebe quantos ficaram de fora.
     *
     * @return Falso se nao havia amostra alguma.
     */
    static bool media_robusta_(const int32_t *dados, uint8_t n, int32_t &saida,
                               uint8_t &usadas, uint8_t &rejeitadas);

    /**
     * @brief Piso para a largura aceita em torno da mediana, em contagens.
     *
     * Sem piso, uma sequencia muito quieta daria MAD zero e qualquer amostra
     * fora da mediana exata seria rejeitada. A 455 contagens por grama, oito
     * contagens sao cerca de 18 mg: ruido, nao sinal.
     */
    static constexpr int32_t TARA_DESVIO_MINIMO = 8;

    /// Quantos desvios medianos cabem antes de a amostra virar intrusa.
    static constexpr int32_t TARA_FATOR_MAD = 3;
};
