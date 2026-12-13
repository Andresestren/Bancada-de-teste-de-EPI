#include "barramento_i2c.hpp"

namespace
{
  i2c_master_bus_handle_t barramento = nullptr;
  uint32_t                frequencia = 400000;
}

namespace barramento_i2c
{

bool iniciar(uint8_t pino_sda, uint8_t pino_scl, uint32_t frequencia_hz)
{
  if (barramento != nullptr) return true;

  frequencia = frequencia_hz;

  i2c_master_bus_config_t cfg = {};
  cfg.i2c_port          = I2C_NUM_0;
  cfg.sda_io_num        = (gpio_num_t)pino_sda;
  cfg.scl_io_num        = (gpio_num_t)pino_scl;
  cfg.clk_source        = I2C_CLK_SRC_DEFAULT;
  cfg.glitch_ignore_cnt = 7;

  // Os pull-ups de verdade sao os resistores de 4,7 kOhm da placa. Os internos
  // ficam ligados tambem; em paralelo nao atrapalham.
  cfg.flags.enable_internal_pullup = true;

  return i2c_new_master_bus(&cfg, &barramento) == ESP_OK;
}

bool responde(uint8_t endereco)
{
  if (barramento == nullptr) return false;

  return i2c_master_probe(barramento, endereco, PRAZO_MS) == ESP_OK;
}

i2c_master_dev_handle_t dispositivo(uint8_t endereco)
{
  if (barramento == nullptr) return nullptr;

  i2c_device_config_t cfg = {};
  cfg.dev_addr_length = I2C_ADDR_BIT_LEN_7;
  cfg.device_address  = endereco;
  cfg.scl_speed_hz    = frequencia;

  i2c_master_dev_handle_t handle = nullptr;
  if (i2c_master_bus_add_device(barramento, &cfg, &handle) != ESP_OK) return nullptr;

  return handle;
}

}  // namespace barramento_i2c
