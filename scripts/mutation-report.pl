#!/usr/bin/env perl
#
# Every JSON document scripts/mutation.sh reads: the counts it compares with a budget, and the budget
# it compares them with.
#
# It is a committed file rather than a heredoc inside the script because the counting rule below is
# the difference between a shard of 18 mutants and a shard of 1066, and a rule that lives inside a
# shell heredoc is a rule no test can run. Perl rather than python for the same reason: the suite has
# to exercise this, and the SDK image the suite runs in carries perl and no python.
#
# Usage:
#   mutation-report.pl count <tree> <project>...              # one row per project, then TOTAL
#   mutation-report.pl survivors <tree> <project>             # the surviving mutants, one key per line
#   mutation-report.pl killers <tree> <project>               # one line per kill: the mutant, then the tests that killed it
#   mutation-report.pl compare <first> <second> <project>      # two runs' reports, compared mutant by mutant
#   mutation-report.pl summary <first> <second> <project>      # compare, then the first report's counts and survivors
#   mutation-report.pl budget-survivors <baseline.json> <project>
#   mutation-report.pl field <baseline.json> <name>           # a top-level field, or nothing
#
#   mutation-report.pl entry <baseline.json> <project>        # "yes mutants survivors noCoverage" | "no"
#
# A survivor key is
#
#   path:line:column:mutator:replacement
#
# with the leading /src/ the reports carry stripped. The line and mutator keep it readable in a diff;
# the replacement is what tells two mutants of one span apart, since a String mutator creates one
# mutant per replacement and they share a position. Comparing counts cannot tell a shard that killed
# one survivor and created another from a shard that changed nothing.
#
# killers answers the other question a budget cannot: which test kills what. A mutant's killedBy is a
# list of test ids, and the same document names them under testFiles - one entry per test file the
# runner reported, which is the filtered classes that actually ran. Resolving them here is what makes a
# kill attributable from the artifact after the run and its working tree are gone; copying Stryker's
# console report beside the JSON would keep a second copy of a table this file can already read, in a
# format nothing reads back. A kill whose id the report does not name prints as ?<id>, and a killed
# mutant no test claims keeps its line with an empty column, so a lost attribution shows as such
# instead of disappearing.
#
# The row a count prints is
#
#   project|survived|detected|timedout|never|mutants|excluded
#
# where mutants is the population a budget is measured over - detected + survived + never - and not
# the number of rows the report holds. Those differ: the webhooks shard's first report carries 1066
# rows for the 18 mutants it tested, because Stryker writes a row for every mutant it created,
# including the ones outside the mutate filter and the ones that did not compile.

use strict;
use warnings;

use File::Find ();
use JSON::PP ();

# Keys and replacements carry the source's own characters, and the em dash in `start <= words.Length
# - 1` turns half of them into something perl will not print to a byte handle without a warning.
binmode STDOUT, ':encoding(UTF-8)';

# What each status a Stryker report can carry means to this gate. The list is closed on purpose: a
# status nobody has decided about stops the run instead of falling into whichever branch a reader
# happened to write, which is how 1066 rows became "the mutants in the webhooks shard".
#
#   detected - the run proved the mutant changes what the code does. A failing assertion is one way;
#              Timeout and RuntimeError are the others, where the mutant hung or crashed the test
#              host. A timeout used to be counted by neither branch, so a shard whose mutants hang
#              reported no kill and no survivor for them and looked like a shard with no holes.
#   survived - the tests ran the mutant and passed. That is the hole this gate exists to count.
#   never    - no test reached the mutant. Counted, and budgeted on its own line.
#   excluded - Stryker created the row without running it: outside the mutate filter (Ignored), it
#              did not compile (CompileError), or the run ended first (Pending). Not a mutant of this
#              run, and not part of the population a budget describes.
my %KIND = (
    'Killed'       => 'detected',
    'Timeout'      => 'detected',
    'RuntimeError' => 'detected',
    'Survived'     => 'survived',
    'NoCoverage'   => 'never',
    'Ignored'      => 'excluded',
    'CompileError' => 'excluded',
    'Pending'      => 'excluded',
);

# Two reports agree when they hold the same mutants and say the same thing about each, and what each
# says is the class the counting above assigns rather than the raw status: Killed, Timeout and
# RuntimeError are all detected. Which of the three a mutant lands in is how long its test host was
# allowed, not the answer the code gave - the privacy shard's `Negate expression` on
# PiiRedactor.cs:295 was killed on one run and timed out on the next - so a comparison of statuses
# would call two honest runs a disagreement, and a rule that cannot be met is one that gets waived.
# A mutant one report holds and the other does not is a disagreement, and so is a different class: a
# mutant detected on one run and surviving on the next has not been measured.
#
# Excluded rows are not compared. Stryker created them and never ran them, so they are not part of the
# population a budget describes; their counts are printed for the record.
my %CLASS = (
    'Killed'       => 'detected',
    'Timeout'      => 'detected',
    'RuntimeError' => 'detected',
    'Survived'     => 'survived',
    'NoCoverage'   => 'never',
);

sub usage {
    die "usage:\n"
        . "  mutation-report.pl count <tree> <project>...\n"
        . "  mutation-report.pl survivors <tree> <project>\n"
        . "  mutation-report.pl killers <tree> <project>\n"
        . "  mutation-report.pl compare <first> <second> <project>\n"
        . "  mutation-report.pl summary <first> <second> <project>\n"
        . "  mutation-report.pl budget-survivors <baseline.json> <project>\n"
        . "  mutation-report.pl field <baseline.json> <name>\n"
        . "  mutation-report.pl entry <baseline.json> <project>\n";
}

sub reports {
    my ($directory) = @_;

    return () unless -d $directory;

    my @files;

    File::Find::find(
        {
            no_chdir => 1,
            wanted   => sub {
                push @files, $File::Find::name
                    if -f $File::Find::name && $File::Find::name =~ /[.]json\z/;
            },
        },
        $directory,
    );

    # The last one, as the python this replaces did: a project that ran twice in one tree writes more
    # than one report there, and the newest is the one the run just produced.
    return sort @files;
}

sub decode_file {
    my ($path) = @_;

    open my $handle, '<', $path or die "cannot read $path: $!\n";
    local $/;
    my $text = <$handle>;
    close $handle;

    return JSON::PP->new->decode($text);
}

sub count_values {
    my ($project, $report) = @_;

    my $files = $report->{files} // {};

    keys %$files
        or die "the reports for $project covered no files, so nothing was mutated\n";

    my %count = (detected => 0, survived => 0, never => 0, excluded => 0, timedout => 0);

    for my $file (values %$files) {
        for my $mutant (@{ $file->{mutants} // [] }) {
            my $status = $mutant->{status} // '';
            my $kind   = $KIND{$status}
                // die "the report for $project holds a mutant with status '$status', which "
                . "mutation-report.pl has not classified: decide what it means and add it to "
                . "%KIND before a budget is counted from a run that carries it\n";

            $count{$kind}++;
            $count{timedout}++ if $status eq 'Timeout';
        }
    }

    my $mutants = $count{detected} + $count{survived} + $count{never};

    return (\%count, $mutants);
}

sub count {
    my ($tree, @projects) = @_;

    @projects or usage();

    my $total = 0;

    for my $project (@projects) {
        my ($count, $mutants) = count_values(
            $project,
            decode_file(latest_report($tree, $project, 'mutation-reports')),
        );
        $total += $mutants;

        printf "%s|%d|%d|%d|%d|%d|%d\n",
            $project,
            $count->{survived}, $count->{detected}, $count->{timedout}, $count->{never}, $mutants, $count->{excluded};
    }

    printf "TOTAL|0|0|0|0|%d|0\n", $total;
}

# Every mutant the report holds with the key that identifies it, in file order: the key alone is what
# survivors prints, and killers needs the mutant beside it to read its killedBy.
sub mutant_pairs {
    my ($report) = @_;

    my @pairs;

    for my $file (sort keys %{ $report->{files} // {} }) {
        for my $mutant (@{ $report->{files}{$file}{mutants} // [] }) {
            my $start = ($mutant->{location} // {})->{start} // {};
            my $replacement = $mutant->{replacement} // '';
            $replacement =~ s/\r?\n/\\n/g;

            my $path = $file;
            $path =~ s{^/src/}{};
            $path =~ s{^/}{};

            push @pairs, [
                join(':', $path, $start->{line} // 0, $start->{column} // 0,
                    $mutant->{mutatorName} // '', $replacement),
                $mutant,
            ];
        }
    }

    return @pairs;
}

sub keys_of {
    my ($report, $status) = @_;

    return sort map { $_->[0] }
        grep { ($_->[1]{status} // '') eq $status } mutant_pairs($report);
}

sub survivors {
    my ($tree, $project) = @_;

    defined $project or usage();

    print "$_\n" for keys_of(decode_file(latest_report($tree, $project, 'mutation-reports')), 'Survived');
}

# One line per kill: the mutant's key, then the names of the tests that killed it. The names are read
# from the report's own id table, so a kill can be attributed without keeping anything beside the JSON.
sub killers {
    my ($tree, $project) = @_;

    defined $project or usage();

    my $report = decode_file(latest_report($tree, $project, 'mutation-reports'));

    my %name;

    for my $file (values %{ $report->{testFiles} // {} }) {
        for my $test (@{ $file->{tests} // [] }) {
            my $id = $test->{id} // '';
            $id or next;

            $name{$id} = $test->{name} // $id;
        }
    }

    for my $pair (sort { $a->[0] cmp $b->[0] } mutant_pairs($report)) {
        my ($key, $mutant) = @$pair;

        # A timeout or a runtime error is detected by no test that failed: the mutant hung or crashed
        # the host. count reports those, and there is no killer here to name for them.
        next unless ($mutant->{status} // '') eq 'Killed' || @{ $mutant->{killedBy} // [] };

        # Sorted and deduplicated because killedBy is a set: two runs of the same code should print the
        # same line, and an order Stryker does not promise is not worth a diff.
        my %seen;
        my @names = grep { !$seen{$_}++ } sort map { $name{$_} // "?$_" } @{ $mutant->{killedBy} // [] };

        printf "%s|%s\n", $key, join(', ', @names);
    }
}

# The class of every counted mutant in a report, with the status that put it there so a difference
# can be read without opening the JSON.
sub class_map {
    my ($report) = @_;

    my %map;

    for my $pair (mutant_pairs($report)) {
        my ($key, $mutant) = @$pair;
        my $status = $mutant->{status} // '';

        exists $CLASS{$status} or next;

        $map{$key} = [ $CLASS{$status}, $status ];
    }

    return %map;
}

sub latest_report {
    my ($tree, $project, $layout) = @_;

    my $path = $layout ? "$tree/$layout/$project" : "$tree/$project";
    my @reports = reports($path);

    @reports
        or die "no JSON report for $project under "
        . ($layout ? "$layout/$project" : $path) . "\n";

    return $reports[-1];
}

# Compares two already decoded reports and returns whether they agree, plus the lines compare
# prints. Separate from reading the files so summary decodes each report once for both the
# comparison and the counts the summary script needs.
sub compare_reports {
    my ($first, $second, $left, $right) = @_;

    my @lines;

    for my $side ([ $first, $left ], [ $second, $right ]) {
        my ($name, $map) = @$side;
        my %n = (detected => 0, survived => 0, never => 0, timedout => 0);

        for my $entry (values %$map) {
            $n{ $entry->[0] }++;
            $n{timedout}++ if $entry->[1] eq 'Timeout';
        }

        push @lines, sprintf "%s: %d mutants, %d detected (%d timed out), %d surviving, %d never executed",
            $name, $n{detected} + $n{survived} + $n{never},
            $n{detected}, $n{timedout}, $n{survived}, $n{never};
    }

    my %seen;
    my @differences;

    for my $key (sort keys %$left, keys %$right) {
        next if $seen{$key}++;

        if (!exists $left->{$key}) {
            push @differences, sprintf 'only in %s: %s (%s)', $second, $key, $right->{$key}[1];
        }
        elsif (!exists $right->{$key}) {
            push @differences, sprintf 'only in %s: %s (%s)', $first, $key, $left->{$key}[1];
        }
        elsif ($left->{$key}[0] ne $right->{$key}[0]) {
            push @differences, sprintf 'disagrees: %s (%s=%s, %s=%s)',
                $key, $first, $left->{$key}[1], $second, $right->{$key}[1];
        }
    }

    push @lines, @differences;

    if (@differences) {
        push @lines, '',
            sprintf '%d difference(s): %s and %s are not one measurement',
            scalar(@differences), $first, $second;
        return (0, \@lines);
    }

    push @lines, '',
        sprintf 'agree: %s and %s say the same about all %d mutants', $first, $second, scalar(keys %$left);
    return (1, \@lines);
}

sub compare {
    my ($first, $second, $project) = @_;

    defined $project or usage();

    my %left  = class_map(decode_file(latest_report($first, $project)));
    my %right = class_map(decode_file(latest_report($second, $project)));

    my ($ok, $lines) = compare_reports($first, $second, \%left, \%right);

    print "$_\n" for @$lines;
    exit 1 unless $ok;
}

# Both reports are decoded once. On disagreement the compare lines are printed so the caller can
# show them; on agreement the first report's count row (survived, detected, timedout, never,
# mutants) and survivor keys are printed for scripts/mutation-summary.sh.
sub summary {
    my ($first, $second, $project) = @_;

    defined $project or usage();

    my $first_report  = decode_file(latest_report($first, $project));
    my $second_report = decode_file(latest_report($second, $project));
    my %left  = class_map($first_report);
    my %right = class_map($second_report);

    my ($ok, $lines) = compare_reports($first, $second, \%left, \%right);

    if (!$ok) {
        print "$_\n" for @$lines;
        exit 1;
    }

    my ($count, $mutants) = count_values($project, $first_report);

    printf "count|%d|%d|%d|%d|%d\n",
        $count->{survived}, $count->{detected}, $count->{timedout}, $count->{never}, $mutants;
    printf "survivor|%s\n", $_ for keys_of($first_report, 'Survived');
}

sub budget_survivors {
    my ($path, $project) = @_;

    defined $project or usage();

    my $entry = (decode_file($path)->{projects} // {})->{$project} // {};

    print "$_\n" for sort @{ $entry->{survivingMutants} // [] };
}

sub field {
    my ($path, $name) = @_;

    defined $name or usage();

    my $value = decode_file($path)->{$name} // '';
    print $value;
}

sub entry {
    my ($path, $project) = @_;

    defined $project or usage();

    my $entry = (decode_file($path)->{projects} // {})->{$project};

    if (!$entry) {
        print "no\n";
        return;
    }

    printf "yes %s %s %s\n",
        $entry->{mutants} // '', $entry->{survivors} // '', $entry->{noCoverage} // '';
}

my $mode = shift @ARGV;

if (defined $mode && $mode eq 'count') {
    count(@ARGV);
}
elsif (defined $mode && $mode eq 'survivors') {
    survivors(@ARGV);
}
elsif (defined $mode && $mode eq 'killers') {
    killers(@ARGV);
}
elsif (defined $mode && $mode eq 'compare') {
    compare(@ARGV);
}
elsif (defined $mode && $mode eq 'summary') {
    summary(@ARGV);
}
elsif (defined $mode && $mode eq 'budget-survivors') {
    budget_survivors(@ARGV);
}
elsif (defined $mode && $mode eq 'field') {
    field(@ARGV);
}
elsif (defined $mode && $mode eq 'entry') {
    entry(@ARGV);
}
else {
    usage();
}
