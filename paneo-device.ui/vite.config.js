import { defineConfig } from 'vite';
import plugin from '@vitejs/plugin-react';

// https://vitejs.dev/config/
export default defineConfig({
    plugins: [plugin()],
    server: {
        port: 62588,
        // "npm run dev": API calls go to the running Paneo-Device.Host.
        proxy: {
            "/api": "http://localhost:5080",
            "/health": "http://localhost:5080",
        },
    }
})