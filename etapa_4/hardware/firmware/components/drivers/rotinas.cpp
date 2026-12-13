#include "rotinas.hpp"

Rotinas::Rotinas(Eixo &eixo, TMCDriver &tmc)
  : eixo_(eixo),
    tmc_(tmc)
{
}

// ---------------------------------------------------------------------------
// Entrada
// ---------------------------------------------------------------------------

bool Rotinas::referenciar(int8_t sentido, uint16_t sps, int32_t recuo)
{
  if (ocupado())       { recusa_ = "rotina em andamento";  return false; }
  if (eixo_.ocupado()) { recusa_ = "eixo em movimento";    return false; }
  if (sentido == 0)    { recusa_ = "sentido nulo";         return false; }

  if (!tmc_.presente())
  {
    // Sem UART nao ha leitura de carga, e sem ela o eixo iria contra o batente
    // sem nada para manda-lo parar.
    recusa_ = "driver sem resposta, sem deteccao de batente";
    return false;
  }

  sentido_ = (sentido > 0) ? 1 : -1;
  sps_ref_ = (sps == 0) ? SPS_REFERENCIA : sps;
  // Recuo zero cai no padrao, e nao em "nao afastar": marcar a origem em cima
  // do batente a deixaria num ponto onde o mecanismo ja esta sob esforco.
  recuo_   = (recuo == 0) ? RECUO_PADRAO : ((recuo < 0) ? -recuo : recuo);

  suspender_ajustes_();

  eixo_.habilitar(true);

  if (!eixo_.girar(sentido_, sps_ref_))
  {
    recusa_ = eixo_.ultima_recusa();
    restaurar_ajustes_();
    return false;
  }

  // Zera o acompanhamento da autoescala: ela recomeca a cada movimento.
  desde_pwm_ms_ = 0;
  pwm_anterior_ = 0;
  pwm_estaveis_ = 0;
  diag_subiu_   = false;
  carga_livre_  = 0;

  resultado_ = "";
  recusa_    = "";
  ir_para_(Estado::RefAcelerando);

  return true;
}

bool Rotinas::ciclar(int32_t pos_a, int32_t pos_b, uint16_t ciclos,
                     uint32_t pausa_ms, uint16_t sps)
{
  if (ocupado())        { recusa_ = "rotina em andamento"; return false; }
  if (eixo_.ocupado())  { recusa_ = "eixo em movimento";   return false; }
  if (pos_a == pos_b)   { recusa_ = "as duas posicoes sao a mesma"; return false; }

  pos_a_      = pos_a;
  pos_b_      = pos_b;
  total_      = ciclos;
  feitos_     = 0;
  pausa_ms_   = pausa_ms;
  sps_ciclo_  = (sps == 0) ? Eixo::SPS_PADRAO : sps;

  eixo_.habilitar(true);

  if (!eixo_.mover_para(pos_a_, sps_ciclo_))
  {
    recusa_ = eixo_.ultima_recusa();
    return false;
  }

  recusa_ = "";
  ir_para_(Estado::CicloIndoA);

  return true;
}

void Rotinas::cancelar(void)
{
  if (!ocupado()) return;

  eixo_.parar();

  const bool ajustes_suspensos = (estado_ == Estado::RefAcelerando
                               || estado_ == Estado::RefProcurando
                               || estado_ == Estado::RefRecuando);

  if (ajustes_suspensos) restaurar_ajustes_();

  encerrar_("cancelado pelo operador");
}

// ---------------------------------------------------------------------------
// A origem
// ---------------------------------------------------------------------------

bool Rotinas::origem_valida(void) const
{
  // Duas condicoes, e as duas precisam valer. A primeira e historica: houve um
  // referenciamento, ou o operador afirmou a origem. A segunda e do agora: o
  // eixo nao perdeu a contagem desde entao.
  return origem_marcada_ && !eixo_.referencia_suspeita();
}

// ---------------------------------------------------------------------------
// As posicoes de trabalho
// ---------------------------------------------------------------------------

bool Rotinas::definir_posicoes(int32_t afastada, int32_t medicao)
{
  if (afastada < 0 || medicao < 0)
  {
    recusa_ = "as posicoes sao contadas da origem e nao podem ser negativas";
    return false;
  }

  if (medicao <= afastada)
  {
    // A de medicao fica mais longe da origem que a afastada: a origem e o
    // batente do motor, e e dali que o eixo caminha em direcao ao prato.
    recusa_ = "a posicao de medicao precisa ser maior que a afastada";
    return false;
  }

  if (medicao > Eixo::mm_para_passos(Eixo::CURSO_MM))
  {
    recusa_ = "a posicao de medicao passa do curso mecanico do fuso";
    return false;
  }

  afastada_    = afastada;
  medicao_     = medicao;
  posicoes_ok_ = true;

  /*
   * O limite de curso E a posicao de medicao.
   *
   * Nao ha nada a fazer alem dela: e onde o protetor e solto sobre o prato, e
   * passar dali seria ir contra a celula. Derivar o teto daqui, em vez de
   * marca-lo a parte, elimina a chance de os dois numeros discordarem.
   */
  eixo_.definir_teto(true, medicao_);
  eixo_.definir_piso(true, 0);

  return true;
}

void Rotinas::esquecer_posicoes(void)
{
  afastada_    = 0;
  medicao_     = 0;
  posicoes_ok_ = false;

  eixo_.definir_teto(false);
}

// ---------------------------------------------------------------------------
// Maquina de estados
// ---------------------------------------------------------------------------

void Rotinas::processar(uint32_t decorrido_ms)
{
  if (estado_ == Estado::Ocioso) return;

  no_estado_ms_ += decorrido_ms;

  switch (estado_)
  {
    // -----------------------------------------------------------------------
    case Estado::RefAcelerando:
    {
      /*
       * A deteccao fica desarmada ate a leitura de carga passar a significar
       * algo, e o que decide isso nao e o relogio.
       *
       * O StealthChop mede a resistencia da bobina sozinho nos primeiros ciclos
       * de movimento. Enquanto essa autoescala trabalha, o SG_RESULT sobe de
       * baixo para cima sem relacao nenhuma com a carga: medido nesta bancada,
       * 14, depois 66, 76, 86, com o eixo girando solto o tempo todo. Armar no
       * meio dessa subida dispara sozinho, porque o numero ainda esta abaixo de
       * onde vai parar.
       *
       * Havia aqui um tempo fixo de 400 ms, que caia bem no meio da subida. Por
       * isso agora quem da o sinal e o PWM_SCALE_SUM parando de mudar, que e a
       * propria autoescala dizendo que terminou.
       */
      desde_pwm_ms_ += decorrido_ms;

      if (desde_pwm_ms_ >= PERIODO_PWM_MS)
      {
        desde_pwm_ms_ = 0;

        const uint8_t pwm = tmc_.pwm_escala();

        // Mais ou menos um conta como igual: o valor treme um pouco mesmo
        // depois de assentado, e exigir identidade esperaria para sempre.
        const uint8_t diferenca = (pwm > pwm_anterior_)
            ? (uint8_t)(pwm - pwm_anterior_)
            : (uint8_t)(pwm_anterior_ - pwm);

        if (diferenca <= 1 && pwm != 0) pwm_estaveis_++;
        else                            pwm_estaveis_ = 0;

        pwm_anterior_ = pwm;
      }

      const bool assentou = (no_estado_ms_ >= ESTABILIZACAO_MS)
                         && (pwm_estaveis_ >= LEITURAS_ESTAVEIS);

      const bool cansou = (no_estado_ms_ >= ESTABILIZACAO_MAXIMA_MS);

      if (!assentou && !cansou) break;

      // Em regime, o proprio chip informa o periodo entre passos. Adotar o
      // dobro como limite dispensa calcular a partir do relogio interno e do
      // microstep, e acompanha sozinho qualquer mudanca de velocidade.
      const uint32_t tstep = tmc_.tstep();

      if (tstep == 0 || tstep >= 0xFFFFF)
      {
        // Um periodo invalido pode ser o eixo parado de verdade, ou apenas um
        // quadro perdido no barramento. Desistir na primeira leitura ruim
        // abortaria o referenciamento com a mensagem errada, entao insiste
        // por um tempo antes de concluir que o eixo nao girou.
        if (no_estado_ms_ < ESTABILIZACAO_MAXIMA_MS) break;

        eixo_.parar();
        restaurar_ajustes_();
        encerrar_("o eixo nao girou; confira a habilitacao e a corrente");
        break;
      }

      /*
       * A carga de repouso, guardada agora com o eixo comprovadamente livre.
       *
       * Dela sai a unica conferencia que teria evitado semanas de procura: o
       * ponto de disparo e o DOBRO do limiar, e precisa ficar ABAIXO desta
       * carga. Acima dela, o chip enxerga o eixo como travado desde o primeiro
       * instante, e o referenciamento "encontra o batente" sem ter encostado em
       * nada — marcando uma origem em lugar arbitrario, que e pior que nao
       * marcar nenhuma.
       */
      carga_livre_ = tmc_.sg_result();

      if ((uint16_t)tmc_.sgthrs() * 2 >= carga_livre_ && carga_livre_ > 0)
      {
        eixo_.parar();
        restaurar_ajustes_();
        encerrar_("limiar alto demais: o disparo ficaria acima da carga de "
                  "repouso, e o eixo contaria como travado desde a partida");
        break;
      }

      diag_subiu_ = false;

      tmc_.set_tcoolthrs(tstep * 2);
      ir_para_(Estado::RefProcurando);
      break;
    }

    // -----------------------------------------------------------------------
    case Estado::RefProcurando:
    {
      // O pino e acumulado, nao consultado. O sinal oscila mesmo com o
      // travamento firme — medido em 87,6 % do tempo alto numa condicao
      // permanente —, entao uma leitura isolada pode cair justo num vale e
      // concluir que nada aconteceu.
      if (tmc_.diag()) diag_subiu_ = true;

      if (diag_subiu_)
      {
        // Encostou. Parar na hora, e nao com rampa: cada passo a mais e torque
        // contra um batente rigido.
        eixo_.abortar();
        tmc_.set_tcoolthrs(0);   // desarma antes de qualquer outro movimento

        eixo_.habilitar(true);
        eixo_.mover(-sentido_ * recuo_, sps_ref_);

        ir_para_(Estado::RefRecuando);
        break;
      }

      if (no_estado_ms_ > BUSCA_MAXIMA_MS)
      {
        eixo_.parar();
        restaurar_ajustes_();
        encerrar_("batente nao encontrado; limiar alto demais ou sentido errado");
        break;
      }

      if (!eixo_.ocupado())
      {
        // O eixo parou sem o batente ter disparado.
        restaurar_ajustes_();
        encerrar_("o movimento terminou antes de encontrar o batente");
      }

      break;
    }

    // -----------------------------------------------------------------------
    case Estado::RefRecuando:
    {
      if (eixo_.ocupado()) break;

      // A origem fica aqui, afastada do batente, e nao encostada nele. Marcar
      // em cima do batente deixaria o zero num ponto onde o mecanismo ja esta
      // sob esforco.
      eixo_.definir_zero();
      origem_marcada_ = true;
      restaurar_ajustes_(true);

      encerrar_("batente encontrado e origem marcada", true);
      break;
    }

    // -----------------------------------------------------------------------
    case Estado::CicloIndoA:
    {
      if (eixo_.ocupado()) break;

      ir_para_(Estado::CicloPausaA);
      break;
    }

    case Estado::CicloPausaA:
    {
      soltar_na_pausa_();

      if (no_estado_ms_ < pausa_ms_) break;

      // Solto na pausa, precisa ser energizado antes da perna seguinte: o
      // eixo recusa movimento com o motor solto.
      eixo_.habilitar(true);

      if (!eixo_.mover_para(pos_b_, sps_ciclo_))
      {
        encerrar_(eixo_.ultima_recusa());
        break;
      }

      ir_para_(Estado::CicloIndoB);
      break;
    }

    case Estado::CicloIndoB:
    {
      if (eixo_.ocupado()) break;

      ir_para_(Estado::CicloPausaB);
      break;
    }

    case Estado::CicloPausaB:
    {
      soltar_na_pausa_();

      if (no_estado_ms_ < pausa_ms_) break;

      // Uma ida e uma volta completam um ciclo.
      feitos_++;

      if (total_ != 0 && feitos_ >= total_)
      {
        encerrar_("ciclagem concluida", true);
        break;
      }

      eixo_.habilitar(true);

      if (!eixo_.mover_para(pos_a_, sps_ciclo_))
      {
        encerrar_(eixo_.ultima_recusa());
        break;
      }

      ir_para_(Estado::CicloIndoA);
      break;
    }

    case Estado::Ocioso:
      break;
  }
}

void Rotinas::soltar_na_pausa_(void)
{
  if (no_estado_ms_ < SOLTAR_NA_PAUSA_MS) return;
  if (!eixo_.habilitado() || eixo_.ocupado()) return;

  // Parado e assentado: desenergizar aqui nao custa a referencia, porque o
  // fuso e autotravante e nao ha movimento para cortar.
  eixo_.habilitar(false);
}

// ---------------------------------------------------------------------------
// Ajustes suspensos durante a busca
// ---------------------------------------------------------------------------

void Rotinas::suspender_ajustes_(void)
{
  corrente_salva_ = tmc_.corrente();
  piso_salvo_     = eixo_.piso_ativo();
  teto_salvo_     = eixo_.teto_ativo();
  teto_valor_     = eixo_.teto();
  tcool_salvo_    = tmc_.tcoolthrs();

  // Corrente reduzida: encostar com pouco torque nao machuca o mecanismo, e o
  // motor cede mais cedo, o que torna a queda na leitura de carga mais nitida.
  tmc_.set_corrente(tmc_.corrente_referencia());

  // Os limites guardam uma faixa medida a partir de uma origem que esta
  // justamente sendo redefinida. Mante-los faria o firmware recusar o
  // movimento que vai estabelecer a nova origem.
  eixo_.definir_piso(false);
  eixo_.definir_teto(false);
}

void Rotinas::restaurar_ajustes_(bool origem_mudou)
{
  tmc_.set_corrente(corrente_salva_);
  tmc_.set_tcoolthrs(tcool_salvo_);

  // O piso volta valendo zero, que e a origem — recem-marcada, se houve
  // referenciamento, ou a de antes, se a busca falhou e nada se moveu de lugar
  // na contagem.
  eixo_.definir_piso(piso_salvo_, 0);

  if (!origem_mudou)
  {
    eixo_.definir_teto(teto_salvo_, teto_valor_);
    return;
  }

  /*
   * Com origem nova, o teto antigo guardava uma distancia contada da origem
   * anterior e deixa de valer. Mas as posicoes de trabalho foram medidas deste
   * mesmo batente rigido, que e sempre o mesmo ponto fisico — entao elas
   * continuam valendo, e o teto volta delas.
   *
   * Sem posicoes gravadas, o teto fica desligado: melhor sem limite do que com
   * um numero orfao que parece proteger alguma coisa.
   */
  if (posicoes_ok_) eixo_.definir_teto(true, medicao_);
  else              eixo_.definir_teto(false);
}

void Rotinas::encerrar_(const char *resultado, bool ok)
{
  resultado_ = resultado;
  ultimo_ok_ = ok;
  ir_para_(Estado::Ocioso);
}

void Rotinas::ir_para_(Estado novo)
{
  estado_       = novo;
  no_estado_ms_ = 0;
}
