use strict;
use warnings;
use utf8;
use JSON::PP qw(decode_json encode_json);
use IO::Handle;

binmode STDIN, ':raw';
binmode STDOUT, ':raw';
STDOUT->autoflush(1);

my @ALIASES;
my $MAX_ALIASES = 512;
my $MAX_ALIAS_TEXT_LENGTH = 4096;

sub _emit {
    my ($type, %payload) = @_;
    print encode_json({ type => $type, %payload }), "\n";
}

sub mud_send {
    my ($session, $text) = @_;
    _emit('send', session => $session, text => $text);
}

sub mud_echo {
    my ($session, $text) = @_;
    _emit('echo', session => $session, text => $text);
}

sub mud_log {
    my ($text) = @_;
    _emit('log', text => $text);
}

sub mud_timer {
    my ($seconds, $session, $text) = @_;
    $seconds = 1 if !defined($seconds) || $seconds < 1;
    $seconds = 86400 if $seconds > 86400;
    _emit('timer', seconds => int($seconds), session => $session, text => $text);
}

sub mud_alias {
    my ($pattern, $replacement) = @_;
    $pattern //= '';
    $replacement //= '';

    if (@ALIASES >= $MAX_ALIASES) {
        mud_log("Alias limit reached ($MAX_ALIASES); additional aliases are ignored.");
        return;
    }
    if (length($pattern) > $MAX_ALIAS_TEXT_LENGTH ||
        length($replacement) > $MAX_ALIAS_TEXT_LENGTH) {
        mud_log("Alias rejected: pattern and replacement must not exceed $MAX_ALIAS_TEXT_LENGTH characters.");
        return;
    }

    eval {
        my $compiled = qr/$pattern/;
        push @ALIASES, { pattern => $compiled, replacement => $replacement };
    };
    mud_log("Alias error: $@") if $@;
}

my $script = shift // '';
if ($script ne '' && -f $script) {
    my $loaded = do $script;
    if (!defined $loaded) {
        _emit('log', text => "Script load error: $@ $!");
    }
}

while (my $line = <STDIN>) {
    my $event = eval { decode_json($line) };
    if (!$event || ref($event) ne 'HASH') {
        _emit('log', text => 'Ignored invalid event JSON.');
        next;
    }

    my $name = $event->{event} // '';
    last if $name eq 'shutdown';

    if ($name eq 'input') {
        my $text = $event->{text} // '';
        for my $alias (@ALIASES) {
            if ($text =~ $alias->{pattern}) {
                my @captures = ($text =~ $alias->{pattern});
                my $replacement = $alias->{replacement};
                $replacement =~ s/\$(\d+)/defined($captures[$1 - 1]) ? $captures[$1 - 1] : ''/eg;
                $text =~ s/$alias->{pattern}/$replacement/;
                last;
            }
        }

        $event->{text} = $text;
        my $handled = 0;
        if (defined &main::on_input) {
            my $result = eval { main::on_input($event) };
            if ($@) {
                _emit('log', text => "on_input error: $@");
            } elsif ($result) {
                $handled = 1;
            }
        }

        _emit('input_result', requestId => ($event->{requestId} // ''),
            handled => $handled ? JSON::PP::true : JSON::PP::false, text => $event->{text});
        next;
    }

    my $handler = "main::on_$name";
    no strict 'refs';
    if (defined &{$handler}) {
        eval { &{$handler}($event) };
        _emit('log', text => "$handler error: $@") if $@;
    }
}
