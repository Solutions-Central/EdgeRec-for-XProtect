ARG ARCH=aarch64
ARG VERSION=12.11.0
ARG UBUNTU_VERSION=24.04
ARG REPO=axisecp
ARG SDK=acap-native-sdk

FROM ${REPO}/${SDK}:${VERSION}-${ARCH}-ubuntu${UBUNTU_VERSION}

# CivetWeb (MIT) as a static library, without TLS or CGI: the camera's web server terminates TLS.
ARG CIVETWEB_VERSION=v1.16
WORKDIR /opt/build
RUN git clone --depth 1 --branch ${CIVETWEB_VERSION} https://github.com/civetweb/civetweb.git
WORKDIR /opt/build/civetweb
RUN . /opt/axis/acapsdk/environment-setup* && make lib COPT="-DNO_SSL -DNO_CGI"

WORKDIR /opt/app
COPY ./app .
RUN cat /opt/build/civetweb/LICENSE.md >> LICENSE
RUN . /opt/axis/acapsdk/environment-setup* && acap-build .
