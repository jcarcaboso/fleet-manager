class FleetAgent < Formula
  desc "Node agent for Fleet Manager"
  homepage "https://github.com/jcarcaboso/fleet-manager"
  version "0.17.1"
  license "MIT"

  on_macos do
    depends_on macos: :ventura

    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-agent-macos-arm64.tar.gz"
      sha256 "164eb597d842f25d674c7a8c692b30d36350b648589035f82bbebaf600be625b"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-agent-macos-amd64.tar.gz"
      sha256 "459faeecf182ad3058a775e9b37ebdf8d7d41312dfcd84da8d7f5f876107b807"
    end
  end

  on_linux do
    if Hardware::CPU.arm?
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-agent-linux-arm64.tar.gz"
      sha256 "d40936b5c734c1b648f2f3b9c9e613d8cb5038fa0e3f0bd4758d0a72e5eaa02d"
    else
      url "https://github.com/jcarcaboso/fleet-manager/releases/download/v0.17.1/fleet-agent-linux-amd64.tar.gz"
      sha256 "0f1369acb955c2e1f1839ecfa3e8414220cbfed1e2d84569e5acb648cf2aee0e"
    end
  end

  def install
    bin.install "fleet-agent"
  end

  def caveats
    <<~EOS
      Enroll the Agent, then install and start its background service:

        fleet-agent enroll --link
        fleet-agent service install

      The service runs its own copy of fleet-agent. After `brew upgrade
      fleet-agent`, run `fleet-agent service install` again to switch it to
      the new version. If an older release runs as a Homebrew service,
      `fleet-agent service install` stops it and replaces it.
    EOS
  end

  test do
    assert_match "fleet-agent 0.17.1", shell_output("#{bin}/fleet-agent --version")
    system "#{bin}/fleet-agent", "--help"
  end
end
