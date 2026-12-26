-- Whether the owner wants to see the window of an app that otherwise works out of sight, such as a browser. Off for every app that is there.
ALTER TABLE connectors ADD COLUMN show_window INTEGER NOT NULL DEFAULT 0 CHECK (show_window IN (0, 1));
