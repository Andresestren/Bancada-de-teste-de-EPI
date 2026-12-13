#include "ambiente_bme280.hpp"

#include <cmath>
#include <cstring>

#include "barramento_i2c.hpp"
#include "tempo.hpp"

bool AmbienteBme280::begin(uint8_t endereco)
{
  presente_ = false;

  i2c_ = barramento_i2c::dispositivo(endereco);
  if (i2c_ == nullptr) return false;

  dev_.intf     = BME280_I2C_INTF;
  dev_.intf_ptr = this;
  dev_.read     = &AmbienteBme280::ler_registros_;
  dev_.write    = &AmbienteBme280::escrever_registros_;
  dev_.delay_us = &AmbienteBme280::esperar_us_;

  // Le o identificador, reinicia o sensor e carrega os coeficientes de fabrica.
  if (bme280_init(&dev_) != BME280_OK) return false;

  struct bme280_settings ajustes = {};
  if (bme280_get_sensor_settings(&ajustes, &dev_) != BME280_OK) return false;

  ajustes.osr_t        = BME280_OVERSAMPLING_16X;
  ajustes.osr_p        = BME280_OVERSAMPLING_16X;
  ajustes.osr_h        = BME280_OVERSAMPLING_16X;
  ajustes.filter       = BME280_FILTER_COEFF_OFF;
  ajustes.standby_time = BME280_STANDBY_TIME_0_5_MS;

  if (bme280_set_sensor_settings(BME280_SEL_ALL_SETTINGS, &ajustes, &dev_) != BME280_OK) return false;
  if (bme280_set_sensor_mode(BME280_POWERMODE_NORMAL, &dev_) != BME280_OK) return false;

  // Espera a primeira medida ficar pronta.
  espera_ms(100);

  presente_ = true;
  return true;
}

bool AmbienteBme280::ler(float &temperatura_c, float &umidade_pct, float &pressao_pa)
{
  temperatura_c = umidade_pct = pressao_pa = NAN;

  if (!presente_) return false;

  struct bme280_data dados = {};
  if (bme280_get_sensor_data(BME280_ALL, &dados, &dev_) != BME280_OK) return false;

  temperatura_c = (float)dados.temperature;   // graus Celsius
  umidade_pct   = (float)dados.humidity;      // % de umidade relativa
  pressao_pa    = (float)dados.pressure;      // pascal

  return true;
}

// ---------------------------------------------------------------------------
// Ponte entre a API da Bosch e o I2C do ESP-IDF
// ---------------------------------------------------------------------------

BME280_INTF_RET_TYPE AmbienteBme280::ler_registros_(uint8_t reg, uint8_t *dados, uint32_t n, void *ctx)
{
  AmbienteBme280 *self = static_cast<AmbienteBme280 *>(ctx);

  const esp_err_t erro = i2c_master_transmit_receive(self->i2c_, &reg, 1, dados, n,
                                                     barramento_i2c::PRAZO_MS);

  return (erro == ESP_OK) ? BME280_INTF_RET_SUCCESS : (BME280_INTF_RET_TYPE)-1;
}

BME280_INTF_RET_TYPE AmbienteBme280::escrever_registros_(uint8_t reg, const uint8_t *dados, uint32_t n,
                                                         void *ctx)
{
  AmbienteBme280 *self = static_cast<AmbienteBme280 *>(ctx);

  // A API ja entrega os pares registro/valor intercalados depois do primeiro
  // registro; aqui so se poe o primeiro endereco na frente.
  uint8_t quadro[1 + 2 * 10];
  if (n + 1 > sizeof(quadro)) return (BME280_INTF_RET_TYPE)-1;

  quadro[0] = reg;
  memcpy(&quadro[1], dados, n);

  const esp_err_t erro = i2c_master_transmit(self->i2c_, quadro, n + 1, barramento_i2c::PRAZO_MS);

  return (erro == ESP_OK) ? BME280_INTF_RET_SUCCESS : (BME280_INTF_RET_TYPE)-1;
}

void AmbienteBme280::esperar_us_(uint32_t us, void *ctx)
{
  (void)ctx;

  // Esperas longas cedem a CPU; as curtas sao ativas.
  if (us >= 1000) espera_ms((us + 999) / 1000);
  else            espera_us(us);
}
