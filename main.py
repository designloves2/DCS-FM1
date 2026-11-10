"""DCS-FM1 Mapper entry point."""
import logging
import sys

from PyQt6.QtWidgets import QApplication

from dcsfm1.controller import AppController
from dcsfm1.gui.main_window import MainWindow, apply_dark


def main() -> int:
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    app = QApplication(sys.argv)
    apply_dark(app)
    ctl = AppController()
    ctl.start_dcsbios()
    win = MainWindow(ctl)
    win.show()
    ctl.scan_ports()
    win.refresh_all()
    return app.exec()


if __name__ == "__main__":
    sys.exit(main())
