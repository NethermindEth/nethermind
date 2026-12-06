ARG BASE_IMAGE
FROM ${BASE_IMAGE}
ARG PROFILE
ENV EEZ_PROFILE=${PROFILE}
COPY start-follower.sh /nethermind/start-follower.sh
ENTRYPOINT ["/bin/sh", "/nethermind/start-follower.sh"]
