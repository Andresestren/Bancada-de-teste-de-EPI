#include "led_ws2812.hpp"

namespace
{
  // 40 MHz: 25 ns por tique.
  constexpr uint32_t RESOLUCAO_HZ = 40 * 1000 * 1000;

  constexpr uint16_t T0H = 16;   // 400 ns
  constexpr uint16_t T0L = 34;   // 850 ns
  constexpr uint16_t T1H = 32;   // 800 ns
  constexpr uint16_t T1L = 18;   // 450 ns
}

bool LedWs2812::begin(void)
{
  rmt_tx_channel_config_t canal = {};
  canal.gpio_num          = (gpio_num_t)pino_;
  canal.clk_src           = RMT_CLK_SRC_DEFAULT;
  canal.resolution_hz     = RESOLUCAO_HZ;
  canal.mem_block_symbols = 48;   // minimo do ESP32-S3; 24 bits cabem com folga
  canal.trans_queue_depth = 4;

  if (rmt_new_tx_channel(&canal, &canal_) != ESP_OK) return false;

  rmt_bytes_encoder_config_t bits = {};
  bits.bit0.level0    = 1;
  bits.bit0.duration0 = T0H;
  bits.bit0.level1    = 0;
  bits.bit0.duration1 = T0L;
  bits.bit1.level0    = 1;
  bits.bit1.duration0 = T1H;
  bits.bit1.level1    = 0;
  bits.bit1.duration1 = T1L;
  bits.flags.msb_first = 1;

  if (rmt_new_bytes_encoder(&bits, &codificador_) != ESP_OK) return false;

  return rmt_enable(canal_) == ESP_OK;
}

void LedWs2812::cor(uint8_t r, uint8_t g, uint8_t b)
{
  if (canal_ == nullptr || codificador_ == nullptr) return;

  const uint8_t dados[3] = { r, g, b };

  rmt_transmit_config_t envio = {};
  envio.loop_count = 0;

  // A linha fica em nivel baixo depois do envio; o LED trava a cor apos 50 us
  // parado, e nenhum comando de LED chega tao depressa.
  if (rmt_transmit(canal_, codificador_, dados, sizeof(dados), &envio) == ESP_OK)
  {
    rmt_tx_wait_all_done(canal_, 10);
  }
}
