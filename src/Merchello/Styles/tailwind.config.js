/**
 * Theme-aware colour helper.
 * Resolves a checkout CSS custom property and still supports Tailwind opacity modifiers
 * (e.g. bg-gray-50/70) by mixing with transparent.
 */
const themed = (cssVar, fallback) => ({ opacityValue }) =>
  opacityValue === undefined
    ? `var(${cssVar}, ${fallback})`
    : `color-mix(in srgb, var(${cssVar}, ${fallback}) calc(${opacityValue} * 100%), transparent)`;

/** @type {import('tailwindcss').Config} */
module.exports = {
  content: [
    "../App_Plugins/Merchello/Views/Checkout/**/*.cshtml",
    "../Client/src/checkout/**/*.{ts,js}",
    "../Client/public/js/checkout/**/*.js",
    "../wwwroot/App_Plugins/Merchello/js/checkout/**/*.js"
  ],
  theme: {
    extend: {
      colors: {
        // RGB triplet CSS custom properties allow Tailwind opacity modifiers like bg-accent/5
        primary: 'rgb(var(--color-primary-rgb, 0 0 0) / <alpha-value>)',
        accent: 'rgb(var(--color-accent-rgb, 0 102 255) / <alpha-value>)',
        error: 'rgb(var(--color-error-rgb, 220 38 38) / <alpha-value>)',
        // Neutral scale derived from the merchant's text + background colours (see :root in checkout.css),
        // so every gray-* utility follows the configured checkout theme instead of assuming black-on-white.
        gray: {
          50: themed('--checkout-gray-50', '#f9fafb'),
          100: themed('--checkout-gray-100', '#f3f4f6'),
          200: themed('--checkout-gray-200', '#e5e7eb'),
          300: themed('--checkout-gray-300', '#d1d5db'),
          400: themed('--checkout-gray-400', '#9ca3af'),
          500: themed('--checkout-gray-500', '#6b7280'),
          600: themed('--checkout-gray-600', '#4b5563'),
          700: themed('--checkout-gray-700', '#374151'),
          800: themed('--checkout-gray-800', '#1f2937'),
          900: themed('--checkout-gray-900', '#111827'),
        },
        surface: themed('--checkout-surface', '#ffffff'),
      },
      fontFamily: {
        heading: ['var(--font-heading, system-ui)', 'system-ui', 'sans-serif'],
        body: ['var(--font-body, system-ui)', 'system-ui', 'sans-serif'],
      }
    }
  },
  plugins: []
}
