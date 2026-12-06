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
      },
      fontFamily: {
        heading: ['var(--font-heading, system-ui)', 'system-ui', 'sans-serif'],
        body: ['var(--font-body, system-ui)', 'system-ui', 'sans-serif'],
      }
    }
  },
  plugins: []
}
