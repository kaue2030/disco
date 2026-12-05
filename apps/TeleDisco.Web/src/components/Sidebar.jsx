import Logo from './Logo.jsx';
import { useDisco } from '../store.jsx';

const SECTIONS = ['Unidade', 'Sincronizar', 'Cinema', 'Opções', 'Registro'];

export default function Sidebar() {
  const { section, setSection, isAuthenticated, account } = useDisco();

  return (
    <aside className="sidebar">
      <div className="brand">
        <Logo size={38} />
        <div>
          <h1>TeleDisco</h1>
          <p>Telegram como HD</p>
        </div>
      </div>

      <nav className="nav" aria-label="Navegação principal">
        {isAuthenticated &&
          SECTIONS.map((item) => (
            <button
              key={item}
              type="button"
              className={`nav-item${section === item ? ' active' : ''}`}
              onClick={() => setSection(item)}
            >
              {item}
            </button>
          ))}
      </nav>

      <div className="sidebar-footer">
        {isAuthenticated && account && (
          <div className="connected-as">
            <div className="label">Conectado como</div>
            <div className="name" title={account.displayName}>
              {account.displayName}
            </div>
          </div>
        )}
        <div className="sidebar-divider" />
        <div className="sidebar-bottom-row">
          <span className="version">TeleDisco • 1 PB</span>
          <span className="chip-portable">Portátil</span>
        </div>
      </div>
    </aside>
  );
}
