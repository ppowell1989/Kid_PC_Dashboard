# GameBoundaries website

Private review site at gameboundaries.havitz.gg, behind one shared password.

- `pages/`: one HTML fragment per page. `layout.html` wraps them, `assets/site.css` styles them.
- `server.py`: serves everything, pictures included, only after the password.
- `tools/dashboard_shots.py`: parent dashboard screenshots from a throwaway hub with a made-up family.
  Kid screen pictures come from CI (`ci-screenshots` branch). `tools/to_webp.py` makes both web-sized.

Try it here: `SITE_PASSWORD_HASH="$(python server.py hash)" python server.py`, then http://localhost:8080.
On the TrueNAS: `sudo bash deploy/truenas-site-setup.sh NAS` (add `--new-password` to change the password).

Before it goes public: game artwork in the screenshots belongs to the publishers, so replace it or get permission.
