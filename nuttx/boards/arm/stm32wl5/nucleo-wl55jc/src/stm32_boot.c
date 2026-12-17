/****************************************************************************
 * boards/arm/stm32wl5/nucleo-wl55jc/src/stm32_boot.c
 *
 * Minimal Ground Station CPU1 (Cortex-M4) bootloader:
 *   - Keeps ALL radio, RF switch, PA/LNA, and UART pins untouched so CPU2
 *     (Cortex-M0+ Ground Station firmware at 0x08032000) has exclusive control.
 *   - No external watchdog task, no global reset, no SPI/Flash/ADC/OBC tasks.
 *   - Ensures FLASH_SRRVR Option Bytes point CPU2 to 0x08032000.
 *   - Pre-enables CPU2 peripheral clocks and boots CPU2 via PWR_CR4_C2BOOT.
 ****************************************************************************/

#include <nuttx/config.h>
#include <stdbool.h>
#include <stdint.h>

#include <nuttx/arch.h>
#include <nuttx/board.h>

#include <stm32wl5.h>
#include <stm32wl5_pwr.h>

#include "arm_internal.h"
#include "nucleo-wl55jc.h"

/* STM32WL55 Flash Option Bytes registers for CPU2 boot address */

#define STM32WL5_FLASH_KEYR   0x58004008UL
#define STM32WL5_FLASH_OPTKEYR 0x5800400CUL
#define STM32WL5_FLASH_SR     0x58004010UL
#define STM32WL5_FLASH_CR     0x58004014UL
#define STM32WL5_FLASH_SRRVR  0x58004080UL

#define FLASH_SR_OPERR        (1UL << 1)
#define FLASH_SR_PROGERR      (1UL << 3)
#define FLASH_SR_WRPERR       (1UL << 4)
#define FLASH_SR_PGAERR       (1UL << 5)
#define FLASH_SR_SIZERR       (1UL << 6)
#define FLASH_SR_PGSERR       (1UL << 7)
#define FLASH_SR_OPTVERR      (1UL << 15)
#define FLASH_SR_BSY          (1UL << 16)
#define FLASH_SR_CFGBSY       (1UL << 18)

#define FLASH_CR_OPTSTRT      (1UL << 17)
#define FLASH_CR_OBL_LAUNCH   (1UL << 27)
#define FLASH_CR_OPTLOCK      (1UL << 30)
#define FLASH_CR_LOCK         (1UL << 31)

/****************************************************************************
 * Private Functions
 ****************************************************************************/

#if defined(CONFIG_ARCH_BOARD_ENABLE_CPU2)
static void stm32wl5_ensure_cpu2_boot_vector(void)
{
  /* SBRV for 0x08032000:
   * (0x08032000 - 0x08000000) >> 2 = 0x32000 >> 2 = 0xC800.
   * Bit 31 (C2OPT) = 1 (Boot from Flash).
   */

  const uint32_t target_sbrv  = (0x00032000UL >> 2);
  const uint32_t target_srrvr = (1UL << 31) | target_sbrv;
  uint32_t srrvr;

  srrvr = getreg32(STM32WL5_FLASH_SRRVR);
  if ((srrvr & 0x8000FFFFUL) == target_srrvr)
    {
      return;
    }

  while (getreg32(STM32WL5_FLASH_SR) & (FLASH_SR_BSY | FLASH_SR_CFGBSY))
    {
      up_udelay(10);
    }

  putreg32(FLASH_SR_OPTVERR | FLASH_SR_WRPERR | FLASH_SR_PROGERR |
           FLASH_SR_OPERR | FLASH_SR_PGAERR | FLASH_SR_PGSERR |
           FLASH_SR_SIZERR, STM32WL5_FLASH_SR);

  if (getreg32(STM32WL5_FLASH_CR) & FLASH_CR_LOCK)
    {
      putreg32(0x45670123UL, STM32WL5_FLASH_KEYR);
      putreg32(0xCDEF89ABUL, STM32WL5_FLASH_KEYR);
    }

  if (getreg32(STM32WL5_FLASH_CR) & FLASH_CR_OPTLOCK)
    {
      putreg32(0x08192A3BUL, STM32WL5_FLASH_OPTKEYR);
      putreg32(0x4C5D6E7FUL, STM32WL5_FLASH_OPTKEYR);
    }

  modifyreg32(STM32WL5_FLASH_SRRVR, 0x8000FFFFUL, target_srrvr);
  modifyreg32(STM32WL5_FLASH_CR, 0, FLASH_CR_OPTSTRT);

  while (getreg32(STM32WL5_FLASH_SR) & (FLASH_SR_BSY | FLASH_SR_CFGBSY))
    {
      up_udelay(10);
    }

  if ((getreg32(STM32WL5_FLASH_SR) &
       (FLASH_SR_OPTVERR | FLASH_SR_WRPERR | FLASH_SR_PROGERR |
        FLASH_SR_OPERR)) != 0 ||
      (getreg32(STM32WL5_FLASH_SRRVR) & 0x8000FFFFUL) != target_srrvr)
    {
      return;
    }

  up_mdelay(50);
  modifyreg32(STM32WL5_FLASH_CR, 0, FLASH_CR_OBL_LAUNCH);
  up_mdelay(200);
}

static bool stm32wl5_cpu2_image_present(void)
{
  const uint32_t sp    = getreg32(0x08032000UL);
  const uint32_t reset = getreg32(0x08032004UL);

  if (sp == 0xffffffffUL || reset == 0xffffffffUL)
    {
      return false;
    }

  if ((sp & 0xfffe0000UL) != 0x20000000UL)
    {
      return false;
    }

  if ((reset & 1UL) == 0UL || reset < 0x08032000UL || reset >= 0x08040000UL)
    {
      return false;
    }

  return true;
}
#endif

/****************************************************************************
 * Public Functions
 ****************************************************************************/

void stm32wl5_board_initialize(void)
{
  /* Leave all GPIOs (PA1, PA2, PA3, PA8, PA9, PA10, PC3, PC4, PC5, etc.)
   * untouched so CPU2 (Ground Station M0+) has exclusive control.
   */

  modifyreg32(0x5800004cUL, 0, (1UL << 0) | (1UL << 1) | (1UL << 2)); /* RCC_AHB2ENR */
  modifyreg32(0x5800014cUL, 0, (1UL << 0) | (1UL << 1) | (1UL << 2)); /* RCC_C2AHB2ENR */
}

void board_boot_cpu2(void)
{
#if defined(CONFIG_ARCH_BOARD_ENABLE_CPU2)
  /* Ensure Option Bytes point CPU2 to 0x08032000 */

  stm32wl5_ensure_cpu2_boot_vector();

  /* Pre-enable CPU2 peripheral clocks:
   * - C2AHB3ENR  (0x58000150): HSEM (19), IPCC (20), FLASH (25)
   * - C2AHB2ENR  (0x5800014C): GPIOA (0), GPIOB (1), GPIOC (2)
   * - C2APB1ENR2 (0x5800015C): LPUART1 (0)
   * - C2APB2ENR  (0x58000160): USART1 (14)
   * - C2APB3ENR  (0x58000164): SUBGHZSPI (0)
   */

  modifyreg32(0x58000150UL, 0, (1UL << 19) | (1UL << 20) | (1UL << 25));
  modifyreg32(0x5800014cUL, 0, (1UL << 0) | (1UL << 1) | (1UL << 2));
  modifyreg32(0x5800015cUL, 0, (1UL << 0));
  modifyreg32(0x58000160UL, 0, (1UL << 14));
  modifyreg32(0x58000164UL, 0, (1UL << 0));

  if (stm32wl5_cpu2_image_present())
    {
      up_mdelay(10);
      stm32wl5_pwr_boot_c2();
    }
#endif
}

#ifdef CONFIG_BOARD_LATE_INITIALIZE
void board_late_initialize(void)
{
  /* Boot CPU2 (Cortex-M0+ Ground Station) immediately and do nothing else */

  board_boot_cpu2();
}
#endif

#ifdef CONFIG_BOARDCTL_IOCTL
int board_ioctl(unsigned int cmd, uintptr_t arg)
{
  UNUSED(cmd);
  UNUSED(arg);
  return -ENOTTY;
}
#endif

#if defined(CONFIG_BOARDCTL_UNIQUEID)
int board_uniqueid(uint8_t *uniqueid)
{
  if (uniqueid == 0)
    {
      return -EINVAL;
    }

  stm32wl5_get_uniqueid(uniqueid);
  return OK;
}
#endif
