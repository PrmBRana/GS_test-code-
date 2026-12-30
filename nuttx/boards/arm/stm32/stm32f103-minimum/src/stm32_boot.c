/****************************************************************************
 * boards/arm/stm32/stm32f103-minimum/src/stm32_boot.c
 *
 * SPDX-License-Identifier: Apache-2.0
 *
 * Licensed to the Apache Software Foundation (ASF) under one or more
 * contributor license agreements.  See the NOTICE file distributed with
 * this work for additional information regarding copyright ownership.  The
 * ASF licenses this file to you under the Apache License, Version 2.0 (the
 * "License"); you may not use this file except in compliance with the
 * License.  You may obtain a copy of the License at
 *
 *   http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS, WITHOUT
 * WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.  See the
 * License for the specific language governing permissions and limitations
 * under the License.
 *
 ****************************************************************************/

/****************************************************************************
 * Included Files
 ****************************************************************************/

#include <nuttx/config.h>
#include <nuttx/spi/spi.h>
#include <nuttx/debug.h>

#include <nuttx/board.h>
#include <arch/board/board.h>

#include "arm_internal.h"
#include "stm32f103_minimum.h"
#include "stm32_gpio.h"
/****************************************************************************
 * Public Functions
 ****************************************************************************/

/****************************************************************************
 * Name: stm32_boardinitialize
 *
 * Description:
 *   All STM32 architectures must provide the following entry point.  This
 *   entry point is called early in the initialization -- after all memory
 *   has been configured and mapped but before any devices have been
 *   initialized.
 *
 ****************************************************************************/

void stm32_boardinitialize(void)
{
  stm32_configgpio(GPIO_RELAY1);
  stm32_configgpio(GPIO_RELAY2);
  stm32_configgpio(GPIO_RELAY3);
  stm32_configgpio(GPIO_RELAY4);
  stm32_configgpio(GPIO_SPDT_SWITCH1);

  /* Configure on-board LEDs if LED support has been selected. */

#ifdef CONFIG_ARCH_LEDS
  board_autoled_initialize();
#endif

  /* Configure SPI chip selects if
   * 1) SPI is not disabled, and
   * 2) the weak function stm32_spidev_initialize() has been brought into
   * the link.
   */

#if defined(CONFIG_STM32_SPI1) || defined(CONFIG_STM32_SPI2)
  stm32_spidev_initialize();
#endif

  /* Initialize USB is
   * 1) USBDEV is selected,
   * 2) the USB controller is not disabled, and
   * 3) the weak function stm32_usbinitialize() has been brought
   * into the build.
   */

#if defined(CONFIG_USBDEV) && defined(CONFIG_STM32_USB)
  stm32_usbinitialize();
#endif
}

void board_relay_set_tx(void)
{
  /* Active-LOW relay module: false (LOW) = ON, true (HIGH) = OFF */

  /* Disable RX before enabling TX */
  stm32_gpiowrite(GPIO_RELAY3, true);
  stm32_gpiowrite(GPIO_RELAY2, false);

  /* Maintain common relay (ON) and spare relay (OFF) states */
  stm32_gpiowrite(GPIO_RELAY1, false);
  stm32_gpiowrite(GPIO_RELAY4, true);

  /* SPDT TTL trigger: HIGH in TX mode */
  stm32_gpiowrite(GPIO_SPDT_SWITCH1, true);
}

void board_relay_set_rx(void)
{
  /* Active-LOW relay module: false (LOW) = ON, true (HIGH) = OFF */

  /* SPDT TTL trigger: LOW/OFF in RX mode */
  stm32_gpiowrite(GPIO_SPDT_SWITCH1, false);

  /* Disable TX before enabling RX */
  stm32_gpiowrite(GPIO_RELAY2, true);
  stm32_gpiowrite(GPIO_RELAY3, false);

  /* Maintain common relay (ON) and spare relay (OFF) states */
  stm32_gpiowrite(GPIO_RELAY1, false);
  stm32_gpiowrite(GPIO_RELAY4, true);
}


/****************************************************************************
 * Name: board_late_initialize
 *
 * Description:
 *   If CONFIG_BOARD_LATE_INITIALIZE is selected, then an additional
 *   initialization call will be performed in the boot-up sequence to a
 *   function called board_late_initialize().  board_late_initialize()
 *   will be called immediately after up_initialize() is called and just
 *   before the initial application is started. This additional
 *   initialization phase may be used, for example, to initialize
 *   board-specific device drivers.
 *
 ****************************************************************************/

#ifdef CONFIG_BOARD_LATE_INITIALIZE
void board_late_initialize(void)
{
  stm32_bringup();
}
#endif
