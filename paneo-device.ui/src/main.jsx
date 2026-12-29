import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import Player from './player/Player.jsx'

createRoot(document.getElementById('root')).render(
  <StrictMode>
    <Player />
  </StrictMode>,
)
