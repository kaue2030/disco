import { useDisco } from './store.jsx';
import Sidebar from './components/Sidebar.jsx';
import LoginScreen from './components/LoginScreen.jsx';
import Unidade from './components/Unidade.jsx';
import Sincronizar from './components/Sincronizar.jsx';
import Opcoes from './components/Opcoes.jsx';
import Registro from './components/Registro.jsx';
import Cinema from './components/Cinema.jsx';

export default function App() {
  const { isAuthenticated, section, statusMessage } = useDisco();

  let content = null;
  if (!isAuthenticated) {
    content = <LoginScreen />;
  } else if (section === 'Sincronizar') {
    content = <Sincronizar />;
  } else if (section === 'Cinema') {
    content = <Cinema />;
  } else if (section === 'Opções') {
    content = <Opcoes />;
  } else if (section === 'Registro') {
    content = <Registro />;
  } else {
    content = <Unidade />;
  }

  return (
    <div className="shell">
      <Sidebar />
      <main className="main">
        <div className="main-scroll">
          <div className="content">{content}</div>
        </div>
        <div className="status-bar" role="status" aria-live="polite">
          {statusMessage}
        </div>
      </main>
    </div>
  );
}
