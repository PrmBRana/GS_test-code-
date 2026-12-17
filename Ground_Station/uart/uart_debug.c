/****************************************************************************
 * uart_debug.c
 *
 * STM32WL55 CPU2 / Cortex-M0+
 *
 * USART1 debug driver for STM32WL55:
 *   - PA9  (AF7) = USART1_TX (Morpho header CN10 pin 21 / Arduino SCL)
 *   - PA10 (AF7) = USART1_RX (Morpho header CN10 pin 33 / Arduino SDA)
 *
 * Configured as AF7, High-Speed Push-Pull with Pull-Up.
 *
 * Dual-core clock gating:
 *   Configures both CPU1 (M4) and CPU2 (M0+) clock enable and sleep-mode
 *   enable registers (RCC_APB2ENR, RCC_C2APB2ENR, RCC_APB2SMENR, RCC_C2APB2SMENR)
 *   to ensure USART1 operates continuously even when CPU1 is sleeping.
 *
 ****************************************************************************/

#include <stdint.h>
#include <stdio.h>
#include <stdarg.h>

#include "stm32wlxx.h"
#include "stm32wlxx_hal.h"
#include "uart_debug.h"

extern void SysTick_Init_CPU2(uint32_t sys_freq_hz);

/*
 * ==========================================================================
 * RCC REGISTERS (Dual-core map: CPU1 and CPU2)
 * Base: 0x58000000UL
 * ==========================================================================
 */

/* CPU1 Clock & Reset */
#define RCC_AHB2ENR       (*(volatile uint32_t *)0x5800004CUL)
#define RCC_APB2ENR       (*(volatile uint32_t *)0x58000060UL)
#define RCC_AHB2SMENR     (*(volatile uint32_t *)0x5800006CUL)
#define RCC_APB2SMENR     (*(volatile uint32_t *)0x58000080UL)
#define RCC_CCIPR         (*(volatile uint32_t *)0x58000088UL)

/* CPU2 (Cortex-M0+) Clock & Sleep Enable */
#define RCC_C2AHB2ENR     (*(volatile uint32_t *)0x5800014CUL)
#define RCC_C2APB2ENR     (*(volatile uint32_t *)0x58000160UL)
#define RCC_C2AHB2SMENR   (*(volatile uint32_t *)0x5800016CUL)
#define RCC_C2APB2SMENR   (*(volatile uint32_t *)0x58000180UL)

/*
 * ==========================================================================
 * GPIOA REGISTERS
 * GPIOA Base: 0x48000000UL
 * ==========================================================================
 */

#define GPIOA_MODER       (*(volatile uint32_t *)0x48000000UL)
#define GPIOA_OTYPER      (*(volatile uint32_t *)0x48000004UL)
#define GPIOA_OSPEEDR     (*(volatile uint32_t *)0x48000008UL)
#define GPIOA_PUPDR       (*(volatile uint32_t *)0x4800000CUL)
#define GPIOA_AFRH        (*(volatile uint32_t *)0x48000024UL)

/*
 * ==========================================================================
 * USART1 REGISTERS
 * Base: 0x40013800UL (APB2 Peripheral)
 * ==========================================================================
 */

#ifndef USART1_BASE
#define USART1_BASE       0x40013800UL
#endif

#define USART1_CR1        (*(volatile uint32_t *)(USART1_BASE + 0x00UL))
#define USART1_CR2        (*(volatile uint32_t *)(USART1_BASE + 0x04UL))
#define USART1_CR3        (*(volatile uint32_t *)(USART1_BASE + 0x08UL))
#define USART1_BRR        (*(volatile uint32_t *)(USART1_BASE + 0x0CUL))
#define USART1_ISR        (*(volatile uint32_t *)(USART1_BASE + 0x1CUL))
#define USART1_ICR        (*(volatile uint32_t *)(USART1_BASE + 0x20UL))
#define USART1_RDR        (*(volatile uint32_t *)(USART1_BASE + 0x24UL))
#define USART1_TDR        (*(volatile uint32_t *)(USART1_BASE + 0x28UL))

/* Control / Status Bits */
#ifndef USART_CR1_UE
#define USART_CR1_UE      (1UL << 0)
#endif
#ifndef USART_CR1_RE
#define USART_CR1_RE      (1UL << 2)
#endif
#ifndef USART_CR1_TE
#define USART_CR1_TE      (1UL << 3)
#endif
#ifndef USART_ISR_TC
#define USART_ISR_TC      (1UL << 6)
#endif
#ifndef USART_ISR_RXNE
#define USART_ISR_RXNE    (1UL << 5)
#endif
#ifndef USART_ISR_TXE
#define USART_ISR_TXE     (1UL << 7)
#endif
#ifndef USART_ISR_ORE
#define USART_ISR_ORE     (1UL << 3)
#endif
#ifndef USART_ISR_NE
#define USART_ISR_NE      (1UL << 2)
#endif
#ifndef USART_ISR_FE
#define USART_ISR_FE      (1UL << 1)
#endif
#ifndef USART_ISR_TEACK
#define USART_ISR_TEACK   (1UL << 21)
#endif

/*
 * Baud rate calculation:
 * SYSCLK = 48 MHz (selected via CCIPR USART1SEL = 01b)
 * Desired baud = 115200 (16x oversampling)
 * BRR = 48,000,000 / 115,200 ≈ 417 (0x01A1)
 */
#define USART1_BRR_48MHZ_115200   417UL

#define UART_RX_RING_SZ  256U
static uint8_t  s_rx_ring[UART_RX_RING_SZ];
static volatile uint16_t s_rx_head;
static volatile uint16_t s_rx_tail;

/* RX is interrupt driven: the main loop blocks for whole TX/RX windows and the
 * USART holds only one byte, so polling alone drops console characters. */
#define USART_CR1_RXNEIE  (1UL << 5)

static void uart_rx_push(uint8_t b)
{
    uint16_t next = (uint16_t)((s_rx_head + 1U) % UART_RX_RING_SZ);
    if (next == s_rx_tail)
        return;
    s_rx_ring[s_rx_head] = b;
    s_rx_head = next;
}

static void uart_rx_drain(void);
/*
 * ==========================================================================
 * USART2 REGISTERS (PA2/PA3 ST-Link VCP on Nucleo-WL55JC2 & first working code)
 * Base: 0x40004400UL (APB1 Peripheral)
 * ==========================================================================
 */

#ifndef USART2_BASE
#define USART2_BASE       0x40004400UL
#endif

#define USART2_CR1        (*(volatile uint32_t *)(USART2_BASE + 0x00UL))
#define USART2_CR2        (*(volatile uint32_t *)(USART2_BASE + 0x04UL))
#define USART2_CR3        (*(volatile uint32_t *)(USART2_BASE + 0x08UL))
#define USART2_BRR        (*(volatile uint32_t *)(USART2_BASE + 0x0CUL))
#define USART2_ISR        (*(volatile uint32_t *)(USART2_BASE + 0x1CUL))
#define USART2_ICR        (*(volatile uint32_t *)(USART2_BASE + 0x20UL))
#define USART2_RDR        (*(volatile uint32_t *)(USART2_BASE + 0x24UL))
#define USART2_TDR        (*(volatile uint32_t *)(USART2_BASE + 0x28UL))

#define UART_BAUDRATE_TARGET      115200UL

/* CPU1 & CPU2 APB1ENR1 / APB1SMENR1 / APB1RSTR1 registers for USART2 (bit 17) */
#define RCC_APB1RSTR1     (*(volatile uint32_t *)0x58000038UL)
#define RCC_APB1ENR1      (*(volatile uint32_t *)0x58000058UL)
#define RCC_C2APB1ENR1    (*(volatile uint32_t *)0x58000158UL)
#define RCC_APB1SMENR1    (*(volatile uint32_t *)0x58000078UL)
#define RCC_C2APB1SMENR1  (*(volatile uint32_t *)0x58000178UL)
#define GPIOA_AFRL        (*(volatile uint32_t *)0x48000020UL)

static uint32_t s_rcc_cfgr_snap   = 0;
static uint32_t s_rcc_msi_snap    = 0;
static uint32_t s_rcc_pll_snap    = 0;
static uint32_t s_usart_brr       = USART1_BRR_48MHZ_115200;

/* Static printf buffer (640 B): keeps large HK/CAMERA JSON off the 1 KB M0+ stack
 * and avoids truncating ~500-byte HK JSON telemetry lines. */
static char s_uart_printf_buf[640];

static void uart_compute_brr(void)
{
    uint32_t sysclk = HAL_RCC_GetSysClockFreq();
    if (sysclk < 1000000UL)
        sysclk = 4000000UL;

    s_rcc_cfgr_snap = RCC->CFGR & (RCC_CFGR_SWS | RCC_CFGR_HPRE);
    s_rcc_msi_snap  = RCC->CR   & (RCC_CR_MSIRANGE | RCC_CR_MSIRGSEL);
    s_rcc_pll_snap  = RCC->PLLCFGR;

    uint32_t ubrr = (sysclk + (UART_BAUDRATE_TARGET / 2UL)) / UART_BAUDRATE_TARGET;
    if (ubrr < 16UL)
        ubrr = 16UL;
    s_usart_brr = ubrr;
}

static void uart_program_peripherals(void)
{
    /* Select SYSCLK (01b) as kernel clock for both USART1 (bits 1:0) and USART2 (bits 3:2) */
    RCC_CCIPR = (RCC_CCIPR & ~((3UL << 0) | (3UL << 2))) | ((1UL << 0) | (1UL << 2));

    /* USART1 (PA9/PA10) */
    USART1_CR1 = 0;
    USART1_CR2 = 0;
    USART1_CR3 = 0;
    USART1_BRR = s_usart_brr;
    USART1_ICR = 0xFFFFFFFFUL;
    USART1_CR1 = USART_CR1_TE | USART_CR1_RE | USART_CR1_UE | USART_CR1_RXNEIE;

    /* USART2 (PA2/PA3 ST-LINK VCP on NUCLEO-WL55JC2 & reference transmitter) */
    USART2_CR1 = 0;
    USART2_CR2 = 0;
    USART2_CR3 = 0;
    USART2_BRR = s_usart_brr;
    USART2_ICR = 0xFFFFFFFFUL;
    USART2_CR1 = USART_CR1_TE | USART_CR1_RE | USART_CR1_UE | USART_CR1_RXNEIE;
}

static void uart_sync_clock_if_changed(void)
{
    uint32_t cfgr = RCC->CFGR & (RCC_CFGR_SWS | RCC_CFGR_HPRE);
    uint32_t msi  = RCC->CR   & (RCC_CR_MSIRANGE | RCC_CR_MSIRGSEL);
    uint32_t pll  = RCC->PLLCFGR;
    if (cfgr == s_rcc_cfgr_snap && msi == s_rcc_msi_snap && pll == s_rcc_pll_snap)
        return;

    /* Wait briefly for any in-flight shift register byte before changing BRR */
    for (uint32_t t = 10000UL; t > 0 && ((USART1_ISR & USART_ISR_TC) == 0); t--) {}
    for (uint32_t t = 10000UL; t > 0 && ((USART2_ISR & USART_ISR_TC) == 0); t--) {}

    uart_compute_brr();
    uart_program_peripherals();
    SystemCoreClockUpdate();
    SysTick_Init_CPU2(HAL_RCC_GetHCLK2Freq());
}

static void uart_rx_drain_isr(void)
{
    uint32_t u_isr = USART1_ISR;
    if (u_isr & (USART_ISR_FE | USART_ISR_NE))
    {
        if (u_isr & USART_ISR_RXNE)
            (void)USART1_RDR;
        USART1_ICR = USART_ISR_ORE | USART_ISR_FE | USART_ISR_NE;
    }
    else if (u_isr & USART_ISR_ORE)
    {
        USART1_ICR = USART_ISR_ORE;
    }
    while (USART1_ISR & USART_ISR_RXNE)
        uart_rx_push((uint8_t)(USART1_RDR & 0xFFUL));

    uint32_t u2_isr = USART2_ISR;
    if (u2_isr & (USART_ISR_FE | USART_ISR_NE))
    {
        if (u2_isr & USART_ISR_RXNE)
            (void)USART2_RDR;
        USART2_ICR = USART_ISR_ORE | USART_ISR_FE | USART_ISR_NE;
    }
    else if (u2_isr & USART_ISR_ORE)
    {
        USART2_ICR = USART_ISR_ORE;
    }
    while (USART2_ISR & USART_ISR_RXNE)
        uart_rx_push((uint8_t)(USART2_RDR & 0xFFUL));
}

static void uart_rx_drain(void)
{
    uint32_t primask = __get_PRIMASK();
    __disable_irq();
    uart_rx_drain_isr();
    __set_PRIMASK(primask);
}

void USART1_IRQHandler(void)  { uart_rx_drain_isr(); }
void USART2_IRQHandler(void)  { uart_rx_drain_isr(); }
void LPUART1_IRQHandler(void) { uart_rx_drain_isr(); }

/*
 * ==========================================================================
 * uart1_init
 * ==========================================================================
 */

void uart1_init(void)
{
  /*
   * 1. Enable GPIOA clock for BOTH CPU1 and CPU2 (Active & Sleep)
   *    Bit 0 = GPIOA in AHB2
   */
  RCC_AHB2ENR     |= (1UL << 0);
  RCC_C2AHB2ENR   |= (1UL << 0);
  RCC_AHB2SMENR   |= (1UL << 0);
  RCC_C2AHB2SMENR |= (1UL << 0);

  /*
   * 2. Configure GPIOA pins:
   *    - PA9  = USART1_TX (AF7)
   *    - PA10 = USART1_RX (AF7)
   *    - PA2  = USART2_TX (AF7)  <-- ST-Link VCP & reference transmitter
   *    - PA3  = USART2_RX (AF7)
   */

  /* MODER: Alternate Function (10b) for PA2, PA3, PA9, PA10 */
  GPIOA_MODER &= ~((3UL << 4) | (3UL << 6) | (3UL << 18) | (3UL << 20));
  GPIOA_MODER |=  ((2UL << 4) | (2UL << 6) | (2UL << 18) | (2UL << 20));

  /* OTYPER: Clear bits 2, 3, 9, 10 to ensure Push-Pull */
  GPIOA_OTYPER &= ~((1UL << 2) | (1UL << 3) | (1UL << 9) | (1UL << 10));

  /* OSPEEDR: Very High Speed for all */
  GPIOA_OSPEEDR |= ((3UL << 4) | (3UL << 6) | (3UL << 18) | (3UL << 20));

  /* PUPDR: Pull-up on TX and RX lines */
  GPIOA_PUPDR &= ~((3UL << 4) | (3UL << 6) | (3UL << 18) | (3UL << 20));
  GPIOA_PUPDR |=  ((1UL << 4) | (1UL << 6) | (1UL << 18) | (1UL << 20));

  /* AFRL: PA2 (AF7 = USART2_TX, bits 11:8), PA3 (AF7 = USART2_RX, bits 15:12) */
  GPIOA_AFRL &= ~((0xFUL << 8) | (0xFUL << 12));
  GPIOA_AFRL |=  ((7UL << 8)   | (7UL << 12));

  /* AFRH: PA9 (AF7 = USART1_TX, bits 7:4), PA10 (AF7 = USART1_RX, bits 11:8) */
  GPIOA_AFRH &= ~((0xFUL << 4) | (0xFUL << 8));
  GPIOA_AFRH |=  ((7UL << 4)   | (7UL << 8));

  /*
   * 3. Enable USART1 (APB2 bit 14) and USART2 (APB1 bit 17) clocks
   */
  RCC_APB2ENR     |= (1UL << 14);
  RCC_C2APB2ENR   |= (1UL << 14);
  RCC_APB2SMENR   |= (1UL << 14);
  RCC_C2APB2SMENR |= (1UL << 14);

  RCC_APB1ENR1     |= (1UL << 17);
  RCC_C2APB1ENR1   |= (1UL << 17);
  RCC_APB1SMENR1   |= (1UL << 17);
  RCC_C2APB1SMENR1 |= (1UL << 17);

  /* Clean reset of USART2 (matches working reference transmitter) */
  RCC_APB1RSTR1 |=  (1UL << 17);
  RCC_APB1RSTR1 &= ~(1UL << 17);

  /*
   * 4. Compute BRR from active SYSCLK (4 MHz MSI / 16 MHz HSI / 32 MHz HSE / 48 MHz PLL)
   *    and initialize USART1 (PA9/PA10) + USART2 (PA2/PA3 ST-LINK VCP)
   */
  uart_compute_brr();
  uart_program_peripherals();

  NVIC_SetPriority(USART1_IRQn, 3);
  NVIC_SetPriority(USART2_IRQn, 3);
  NVIC_EnableIRQ(USART1_IRQn);
  NVIC_EnableIRQ(USART2_IRQn);
}

/*
 * ==========================================================================
 * uart1_putc - Emits to BOTH USART1 (PA9) and USART2 (PA2)
 * ==========================================================================
 */

void uart1_putc(char c)
{
  uart_rx_drain();

  /* Re-enable CPU2 clock gates in case M4 cleared them during its boot cycle */
  RCC_C2APB2ENR  |= (1UL << 14);   /* USART1 */
  RCC_C2APB1ENR1 |= (1UL << 17);   /* USART2 */

  /* Auto-adapt baud rate & SysTick if CPU1 (M4) changed SYSCLK after boot */
  uart_sync_clock_if_changed();

  /* USART1 (PA9 / PA10) - external USB-UART header console */
  if ((USART1_CR1 & (USART_CR1_UE | USART_CR1_TE)) != (USART_CR1_UE | USART_CR1_TE))
    {
      RCC_CCIPR = (RCC_CCIPR & ~(3UL << 0)) | (1UL << 0);
      USART1_CR1 = 0;
      USART1_BRR = s_usart_brr;
      USART1_ICR = 0xFFFFFFFFUL;
      USART1_CR1 = USART_CR1_TE | USART_CR1_RE | USART_CR1_UE | USART_CR1_RXNEIE;
    }

  if (USART1_ISR & 0x0FUL) { USART1_ICR = 0x0FUL; }

  {
    uint32_t t = 20000UL;
    while (((USART1_ISR & USART_ISR_TXE) == 0) && (t > 0)) { t--; }
    if (t > 0) { USART1_TDR = (uint32_t)(uint8_t)c; }
  }

  /* USART2 (PA2 / PA3) - NUCLEO-WL55JC2 onboard ST-LINK VCP (/dev/ttyACM*) */
  if ((USART2_CR1 & (USART_CR1_UE | USART_CR1_TE)) != (USART_CR1_UE | USART_CR1_TE))
    {
      RCC_CCIPR = (RCC_CCIPR & ~(3UL << 2)) | (1UL << 2);
      USART2_CR1 = 0;
      USART2_BRR = s_usart_brr;
      USART2_ICR = 0xFFFFFFFFUL;
      USART2_CR1 = USART_CR1_TE | USART_CR1_RE | USART_CR1_UE | USART_CR1_RXNEIE;
    }

  if (USART2_ISR & 0x0FUL) { USART2_ICR = 0x0FUL; }

  {
    uint32_t t = 20000UL;
    while (((USART2_ISR & USART_ISR_TXE) == 0) && (t > 0)) { t--; }
    if (t > 0) { USART2_TDR = (uint32_t)(uint8_t)c; }
  }
}


/*
 * ==========================================================================
 * uart1_puts
 * ==========================================================================
 */

void uart1_puts(const char *s)
{
  if (s == NULL)
    {
      return;
    }

  while (*s != '\0')
    {
      if (*s == '\n')
        {
          uart1_putc('\r');
        }
      uart1_putc(*s);
      s++;
    }
}

/*
 * ==========================================================================
 * uart1_printf
 * ==========================================================================
 */

void uart1_printf(const char *fmt, ...)
{
  va_list args;

  va_start(args, fmt);
  vsnprintf(s_uart_printf_buf, sizeof(s_uart_printf_buf), fmt, args);
  va_end(args);

  uart1_puts(s_uart_printf_buf);
}

/*
 * ==========================================================================
 * uart1_try_getc
 * ==========================================================================
 */

int uart1_try_getc(uint8_t *out_byte)
{
  if (out_byte == NULL)
    {
      return 0;
    }

  uart_sync_clock_if_changed();
  uart_rx_drain();

  if (s_rx_head == s_rx_tail)
    return 0;

  *out_byte = s_rx_ring[s_rx_tail];
  s_rx_tail = (uint16_t)((s_rx_tail + 1U) % UART_RX_RING_SZ);
  return 1;
}

/*
 * ==========================================================================
 * Backward-Compatibility Wrappers (uart2_* -> uart1_*)
 * ==========================================================================
 */

void uart2_init(void)
{
  uart1_init();
}

void uart2_putc(char c)
{
  uart1_putc(c);
}

void uart2_puts(const char *s)
{
  uart1_puts(s);
}

void uart2_printf(const char *fmt, ...)
{
  va_list args;

  va_start(args, fmt);
  vsnprintf(s_uart_printf_buf, sizeof(s_uart_printf_buf), fmt, args);
  va_end(args);

  uart1_puts(s_uart_printf_buf);
}

int uart2_try_getc(uint8_t *out_byte)
{
  return uart1_try_getc(out_byte);
}