import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { HashRouter } from 'react-router-dom'
import App from './App'
import { createWechatClient } from '@/lib/client'
import { WechatClientProvider } from '@/lib/clientContext'
import './index.css'

const client = createWechatClient()

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <WechatClientProvider client={client}>
      <HashRouter>
        <App />
      </HashRouter>
    </WechatClientProvider>
  </StrictMode>,
)
