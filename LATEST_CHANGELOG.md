## v1.14.0 (minor)

Changes since v1.13.0:

- Return a refused lock listing verbatim, headers and body included [minor] (Claude)
- Report a transport error on one lock item per item, not as a 500 [patch] (Claude)
- Take each list whole from the configuration source that wins it [patch] (Claude)
- Match allow-list patterns in linear time, and refuse a timed-out match [patch] (Claude)
- Keep transfer URL tokens out of the request logs [patch] (#170) (matt-edmondson)
- Stop the tool watching its working directory for appsettings.json changes [patch] (#171) (matt-edmondson)

