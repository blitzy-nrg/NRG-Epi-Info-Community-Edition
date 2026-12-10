import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './App';
// The client's only stylesheet imports: tokens.css defines all shared custom properties,
// and app.css reads them with var().
import './styles/tokens.css';
import './styles/app.css';

// Browser entry point: mounts the root component into the element index.html provides. Launch parameters are
// read by App itself, so nothing is parsed here.
const container = document.getElementById('root');
if (container === null) {
  throw new Error('Data Entry client: the root element with id "root" is missing from index.html.');
}

createRoot(container).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
