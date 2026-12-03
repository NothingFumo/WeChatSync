import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import { fileURLToPath, URL } from 'node:url'

// 构建产物直接落到 Ktor 静态资源目录，由服务端同源托管。
// base=/static/ 对应 Ktor 的 staticResources("/static", "static")。
export default defineConfig({
  plugins: [react(), tailwindcss()],
  base: '/static/',
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  build: {
    outDir: '../src/main/resources/static',
    emptyOutDir: true,
  },
  server: {
    proxy: {
      '/api': 'http://127.0.0.1:5032',
    },
  },
})
