FROM public.ecr.aws/lambda/provided:al2023

# Install build tools
RUN dnf install -y \
    gcc-c++ \
    make \
    cmake \
    libcurl-devel \
    git \
    tar \
    zip \
    unzip \
    wget
WORKDIR /build
